// Copyright (c) 2023-2026 ktsu-dev contributors

[assembly: DoNotParallelize]

// Most tests here exercise the synchronous Stop() on purpose: what it does while a run is still in
// flight is the behavior under test, and StopAsync() would wait that run out. StopAsync() has tests of its own.
#pragma warning disable CA1849 // Call async methods when in an async method

namespace ktsu.IntervalAction.Test;

using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;

[TestClass]
public class IntervalActionTests
{
	[TestMethod]
	public async Task ActionExecutesAfterIntervalFromLastCompletion()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(100),
			ActionInterval = TimeSpan.FromMilliseconds(300),
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastCompletion
		};

		IntervalAction actionInstance = IntervalAction.Start(options);

		// Wait long enough to allow multiple executions.
		await Task.Delay(1100).ConfigureAwait(false);
		actionInstance.Stop();

		// Expect at least 3 executions.
		Assert.IsGreaterThanOrEqualTo(3, counter, $"Expected at least 3 executions, but got {counter}.");

		actionInstance.RethrowExceptions();
	}

	[TestMethod]
	public async Task NoOverlappingExecutions()
	{
		int executions = 0;
		// Simulate a long-running action so that overlapping is prevented.
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(50),
			ActionInterval = TimeSpan.FromMilliseconds(100),
			Action = () =>
			{
				Interlocked.Increment(ref executions);
				// Simulate a long running task.
				Thread.Sleep(500);
			},
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction actionInstance = IntervalAction.Start(options);

		// Allow several polling cycles.
		await Task.Delay(1200).ConfigureAwait(false);
		actionInstance.Stop();

		// With a long-running action, overlapping should be prevented resulting in fewer executions.
		Assert.IsLessThanOrEqualTo(3, executions, $"Expected no overlapping executions, but got {executions} executions.");

		actionInstance.RethrowExceptions();
	}

	[TestMethod]
	public async Task RestartResumesExecution()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(100),
			ActionInterval = TimeSpan.FromMilliseconds(300),
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastCompletion
		};

		IntervalAction actionInstance = IntervalAction.Start(options);

		// Allow some executions.
		await Task.Delay(700).ConfigureAwait(false);
		actionInstance.Stop();
		int countAfterStop = counter;

		// Wait to ensure no further execution occurs after stopping.
		await Task.Delay(500).ConfigureAwait(false);
		Assert.AreEqual(countAfterStop, counter, "No executions should occur after stopping.");

		// Restart the polling.
		await actionInstance.RestartAsync().ConfigureAwait(false);
		await Task.Delay(700).ConfigureAwait(false);
		actionInstance.Stop();
		Assert.IsGreaterThan(countAfterStop, counter, "Executions should resume after restarting.");

		actionInstance.RethrowExceptions();
	}

	[TestMethod]
	public void StartNullOptionsThrows()
	{
		Assert.ThrowsExactly<ArgumentNullException>(() => IntervalAction.Start(null!));
	}

	[TestMethod]
	public void StartNullActionThrows()
	{
		// Arrange
		// Using null-forgiving operator to bypass the compile-time requirement.
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = null!,
			IntervalType = IntervalType.FromLastCompletion
		};
		Assert.ThrowsExactly<ArgumentNullException>(() => IntervalAction.Start(options));
	}

	[TestMethod]
	public void StartWithoutActionOrAsyncActionThrows()
	{
		Assert.ThrowsExactly<ArgumentNullException>(() => IntervalAction.Start(new IntervalActionOptions()));
	}

	[TestMethod]
	public void StartWithNullAsyncActionAndNoActionThrows()
	{
		Func<CancellationToken, Task>? configuredWork = null;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			AsyncAction = configuredWork,
		};
		Assert.ThrowsExactly<ArgumentNullException>(() => IntervalAction.Start(options));
	}

	[TestMethod]
	[DataRow(-2000)]
	[DataRow(0)]
	[DataRow(-1)] // Timeout.InfiniteTimeSpan
	public void StartNonPositivePollingIntervalThrows(int pollingIntervalMilliseconds)
	{
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(pollingIntervalMilliseconds),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = () => { },
			IntervalType = IntervalType.FromLastCompletion
		};
		Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntervalAction.Start(options));
	}

	[TestMethod]
	[DataRow(2)]
	[DataRow(-1)]
	public void StartUndefinedIntervalTypeThrows(int intervalType)
	{
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(100),
			ActionInterval = TimeSpan.FromSeconds(1),
			Action = () => { },
			IntervalType = (IntervalType)intervalType
		};
		Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntervalAction.Start(options));
	}

	[TestMethod]
	[DataRow(1L)] // Task.Delay truncates this to zero and spins a core
	[DataRow(5_000L)] // 500 microseconds
	[DataRow(9_999L)] // just under a millisecond
	[DataRow(21_474_836_480_000L)] // one millisecond over int.MaxValue
	[DataRow(51_840_000_000_000L)] // 60 days, which Task.Delay rejects after the first run
	public void StartPollingIntervalOutsideTaskDelayRangeThrows(long pollingIntervalTicks)
	{
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromTicks(pollingIntervalTicks),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = () => { },
			IntervalType = IntervalType.FromLastCompletion
		};
		Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => IntervalAction.Start(options));
	}

	[TestMethod]
	[DataRow(10_000L)] // exactly one millisecond
	[DataRow(21_474_836_470_000L)] // exactly int.MaxValue milliseconds
	public void StartPollingIntervalAtTaskDelayLimitsIsAccepted(long pollingIntervalTicks)
	{
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromTicks(pollingIntervalTicks),
			ActionInterval = TimeSpan.FromHours(1),
			Action = () => { },
			IntervalType = IntervalType.FromLastCompletion
		});

		Assert.IsTrue(intervalAction.ShouldPoll, "An interval Task.Delay can honor must start polling.");
		Assert.IsFalse(intervalAction.PollingTask.IsFaulted, "An interval Task.Delay can honor must not fault the polling loop.");
		intervalAction.Stop();
	}

	[TestMethod]
	public async Task RestartStopsPreviousPollingTaskAndStartsNewOne()
	{
		// Arrange
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = () => counter++,
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		// Allow polling to run for a moment.
		await Task.Delay(50).ConfigureAwait(false);

		// Act: Restart polling
		Task oldPollingTask = intervalAction.PollingTask;
		await intervalAction.RestartAsync().ConfigureAwait(false);

		// Assert: The old polling task should have completed.
		Assert.IsTrue(oldPollingTask.IsCompleted, "Old polling task should have completed after restart");

		// Allow new polling task to run a bit.
		await Task.Delay(30).ConfigureAwait(false);
		Assert.IsGreaterThan(0, counter, "Counter should have incremented after restart");

		intervalAction.Stop();

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task RestartRightAfterStopLeavesOnlyOnePollingLoop()
	{
		// Arrange
		int counter = 0;
		TimeSpan pollingInterval = TimeSpan.FromMilliseconds(200);
		IntervalActionOptions options = new()
		{
			PollingInterval = pollingInterval,
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		// Let the loop run its first tick and enter its delay.
		await Task.Delay(50).ConfigureAwait(false);

		// Act: stop, then restart while the old loop is still inside its delay
		Task oldPollingTask = intervalAction.PollingTask;
		intervalAction.Stop();
		await intervalAction.RestartAsync().ConfigureAwait(false);

		// Assert: the old loop has ended rather than being left to resume alongside the new one
		Assert.IsTrue(oldPollingTask.IsCompleted, "Old polling task should have completed before the restart started a new one");
		Assert.AreNotSame(oldPollingTask, intervalAction.PollingTask);

		int counterAtRestart = Volatile.Read(ref counter);
		System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
		await Task.Delay(TimeSpan.FromTicks(pollingInterval.Ticks * 10)).ConfigureAwait(false);
		intervalAction.Stop();
		await intervalAction.PollingTask.ConfigureAwait(false);
		stopwatch.Stop();

		// One loop starts the action at most once per polling interval, plus its first tick
		int executions = Volatile.Read(ref counter) - counterAtRestart;
		int maxExecutionsForOneLoop = (int)(stopwatch.Elapsed.Ticks / pollingInterval.Ticks) + 1;
		Assert.IsLessThanOrEqualTo(maxExecutionsForOneLoop, executions, "The action ran faster than a single polling loop allows");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task StopDuringAPendingRestartKeepsTheActionStopped()
	{
		// Arrange
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(200),
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		// Let the loop run its first tick and enter its delay, so the restart below has to wait for it.
		await Task.Delay(50).ConfigureAwait(false);

		// Act: stop while the restart is still waiting for the old loop to finish
		Task restart = intervalAction.RestartAsync();
		Assert.IsFalse(restart.IsCompleted, "The restart should still be waiting on the old loop's delay.");
		intervalAction.Stop();
		await restart.ConfigureAwait(false);

		// Bounded, because the failure this guards against is a loop that never ends.
		Task pollingTask = intervalAction.PollingTask;
		Assert.AreSame(pollingTask, await Task.WhenAny(pollingTask, Task.Delay(1000)).ConfigureAwait(false), "The polling loop should end after Stop, even with a restart pending.");

		int counterAfterStop = Volatile.Read(ref counter);
		await Task.Delay(500).ConfigureAwait(false);

		// Assert: the later Stop wins over the earlier restart
		Assert.AreEqual(counterAfterStop, Volatile.Read(ref counter), "The action should not run after Stop, even with a restart pending.");
		Assert.IsTrue(intervalAction.PollingTask.IsCompleted, "No polling loop should be running after Stop.");

		// A restart requested after the stop still resumes polling.
		await intervalAction.RestartAsync().ConfigureAwait(false);
		await Task.Delay(50).ConfigureAwait(false);
		Assert.IsGreaterThan(counterAfterStop, Volatile.Read(ref counter), "A restart after Stop should resume execution.");

		intervalAction.Stop();
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task StopPollingTaskStopsExecuting()
	{
		// Arrange
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		// Allow the polling loop to execute a few times.
		await Task.Delay(30).ConfigureAwait(false);

		// Act: StopAsync returns only once the loop has exited and the last run has finished, so
		// nothing is left that could still change the counter
		await intervalAction.StopAsync().ConfigureAwait(false);
		int counterAfterStop = Volatile.Read(ref counter);

		// Wait additional time to verify no further actions are executed.
		await Task.Delay(30).ConfigureAwait(false);
		Assert.AreEqual(counterAfterStop, Volatile.Read(ref counter));
		Assert.IsTrue(intervalAction.PollingTask.IsCompleted, "The polling loop should have exited.");
		Assert.IsTrue(intervalAction.ActionTask?.IsCompleted ?? true, "No run should still be in flight.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task NoActionRunsOrStartsAfterStopAsync()
	{
		// Arrange: polling and running as fast as the class allows, so a stop usually lands while a run
		// has been dispatched to the thread pool but has not begun, or is in progress
		const int trials = 500;
		int startedAfterStop = 0;
		int runningAtStop = 0;

		for (int trial = 0; trial < trials; trial++)
		{
			int running = 0;
			int stopped = 0;
			int startedLate = 0;
			IntervalActionOptions options = new()
			{
				PollingInterval = TimeSpan.FromMilliseconds(1),
				ActionInterval = TimeSpan.Zero,
				Action = () =>
				{
					Interlocked.Increment(ref running);
					if (Volatile.Read(ref stopped) != 0)
					{
						Interlocked.Increment(ref startedLate);
					}

					Thread.SpinWait(200);
					Interlocked.Decrement(ref running);
				},
				IntervalType = IntervalType.FromLastStart
			};

			IntervalAction intervalAction = IntervalAction.Start(options);
			await Task.Delay(trial % 3).ConfigureAwait(false);

			// Act
			await intervalAction.StopAsync().ConfigureAwait(false);
			Volatile.Write(ref stopped, 1);
			runningAtStop += Volatile.Read(ref running);

			// Give a run that was dispatched but not yet begun the chance to begin, if one could
			await Task.Delay(1).ConfigureAwait(false);
			await Task.Yield();
			startedAfterStop += Volatile.Read(ref startedLate);

			intervalAction.RethrowExceptions();
		}

		// Assert
		string outcome = $"Of {trials} trials, a run was still executing when StopAsync returned in {runningAtStop}, and a run began after it returned in {startedAfterStop}.";
		Assert.AreEqual(0, runningAtStop, outcome);
		Assert.AreEqual(0, startedAfterStop, outcome);
	}

	/// <summary>
	/// A pause followed straight away by a resume. StopAsync() read PollingTask only after the stop, so
	/// when the restart published its new loop first, StopAsync() waited on that loop, which polls until
	/// some later stop, and never completed (ktsu-dev/IntervalAction#91).
	/// </summary>
	[TestMethod]
	public async Task StopAsyncCompletesWhenARestartFollowsIt()
	{
		// Arrange: enough pool threads that StopAsync's continuation and the restart really do race
		const int trials = 3000;
		TimeSpan patience = TimeSpan.FromMilliseconds(500);
		int stopsStillPending = 0;
		int restartsThatNeverRan = 0;
		ThreadPool.GetMinThreads(out int workerThreads, out int completionPortThreads);
		ThreadPool.SetMinThreads(Math.Max(workerThreads, 32), Math.Max(completionPortThreads, 32));

		try
		{
			for (int trial = 0; trial < trials; trial++)
			{
				int runs = 0;
				using IntervalAction intervalAction = IntervalAction.Start(new()
				{
					PollingInterval = TimeSpan.FromMilliseconds(1),
					ActionInterval = TimeSpan.FromMilliseconds(1),
					Action = () => Interlocked.Increment(ref runs),
				});

				// Act: pause, then resume without waiting for the pause to be observed
				Task stop = intervalAction.StopAsync();
				await intervalAction.RestartAsync().ConfigureAwait(false);

				if (await Task.WhenAny(stop, Task.Delay(patience)).ConfigureAwait(false) != stop)
				{
					stopsStillPending++;
				}

				// The restart was requested after the stop, so it must still be polling
				int runsBefore = Volatile.Read(ref runs);
				Stopwatch waited = Stopwatch.StartNew();
				while (Volatile.Read(ref runs) == runsBefore && waited.Elapsed < patience)
				{
					await Task.Delay(1).ConfigureAwait(false);
				}

				if (Volatile.Read(ref runs) == runsBefore)
				{
					restartsThatNeverRan++;
				}

				// A stop that hung on the new loop is released by stopping that loop too
				await intervalAction.StopAsync().ConfigureAwait(false);
				await stop.ConfigureAwait(false);
			}
		}
		finally
		{
			ThreadPool.SetMinThreads(workerThreads, completionPortThreads);
		}

		// Assert
		string outcome = $"Of {trials} pause-then-resume trials, StopAsync was still pending after {patience.TotalMilliseconds} ms in {stopsStillPending}, and the resumed action never ran in {restartsThatNeverRan}.";
		Assert.AreEqual(0, stopsStillPending, outcome);
		Assert.AreEqual(0, restartsThatNeverRan, outcome);
	}

	/// <summary>
	/// An async action that stops its own polling once its work is done. StopAsync() awaited the run it
	/// was called from, which was awaiting StopAsync(), so neither ever finished (ktsu-dev/IntervalAction#103).
	/// </summary>
	[TestMethod]
	public async Task StopAsyncCalledFromInsideTheAsyncActionCompletes()
	{
		// Arrange
		int runs = 0;
		TaskCompletionSource<IntervalAction> self = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource<bool> innerStopReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			AsyncAction = async _ =>
			{
				Interlocked.Increment(ref runs);
				IntervalAction running = await self.Task.ConfigureAwait(false);
				await running.StopAsync().ConfigureAwait(false);
				innerStopReturned.TrySetResult(true);
			},
		});

		// Act
		self.SetResult(intervalAction);

		// Assert
		await AssertStopsFromInsideTheActionAsync(intervalAction, innerStopReturned.Task, () => Volatile.Read(ref runs)).ConfigureAwait(false);
	}

	/// <summary>
	/// The synchronous form of <see cref="StopAsyncCalledFromInsideTheAsyncActionCompletes"/>: a run
	/// that blocks on StopAsync() blocked its pool thread for good (ktsu-dev/IntervalAction#103).
	/// </summary>
	[TestMethod]
	public async Task StopAsyncWaitedOnFromInsideTheActionCompletes()
	{
		// Arrange
		int runs = 0;
		TaskCompletionSource<IntervalAction> self = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource<bool> innerStopReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			Action = () =>
			{
				Interlocked.Increment(ref runs);
				self.Task.GetAwaiter().GetResult().StopAsync().GetAwaiter().GetResult();
				innerStopReturned.TrySetResult(true);
			},
		});

		// Act
		self.SetResult(intervalAction);

		// Assert
		await AssertStopsFromInsideTheActionAsync(intervalAction, innerStopReturned.Task, () => Volatile.Read(ref runs)).ConfigureAwait(false);
	}

	/// <summary>
	/// A synchronous action that hands its shutdown to a background task, the usual way to stop from
	/// inside a run before #103. That task is not the run and the run does not wait on it, so its
	/// StopAsync() must wait for the run to finish. It inherited the run's marker and returned while
	/// the run was still executing (ktsu-dev/IntervalAction#108).
	/// </summary>
	[TestMethod]
	public async Task StopAsyncFromWorkTheActionForkedWaitsForTheRun()
	{
		// Arrange
		TimeSpan patience = TimeSpan.FromSeconds(5);
		TimeSpan runLength = TimeSpan.FromMilliseconds(300);
		int runs = 0;
		bool stopReturnedDuringRun = false;
		TaskCompletionSource<IntervalAction> self = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource<bool> forkedStopReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			Action = () =>
			{
				if (Interlocked.Increment(ref runs) != 1)
				{
					return;
				}

				IntervalAction running = self.Task.GetAwaiter().GetResult();
				_ = Task.Run(async () =>
				{
					await running.StopAsync().ConfigureAwait(false);
					forkedStopReturned.TrySetResult(true);
				});

				// The rest of the run, during which the forked StopAsync() must not return
				Volatile.Write(ref stopReturnedDuringRun, forkedStopReturned.Task.Wait(runLength));
			},
		});

		// Act
		self.SetResult(intervalAction);

		// Assert
		Assert.AreSame(forkedStopReturned.Task, await Task.WhenAny(forkedStopReturned.Task, Task.Delay(patience)).ConfigureAwait(false),
			$"StopAsync called from a task the action started had not returned after {patience.TotalSeconds} s.");
		Assert.IsFalse(Volatile.Read(ref stopReturnedDuringRun),
			"StopAsync called from a task the action started returned while the run was still executing.");
	}

	/// <summary>
	/// An asynchronous action cannot tell its own flow from work it forks, so it documents
	/// <see cref="ExecutionContext.SuppressFlow"/> for handing shutdown to a background task. A
	/// StopAsync() started that way waits for the run (ktsu-dev/IntervalAction#108).
	/// </summary>
	[TestMethod]
	public async Task StopAsyncFromWorkTheAsyncActionForkedWithoutFlowWaitsForTheRun()
	{
		// Arrange
		TimeSpan patience = TimeSpan.FromSeconds(5);
		TimeSpan runLength = TimeSpan.FromMilliseconds(300);
		int runs = 0;
		bool stopReturnedDuringRun = false;
		TaskCompletionSource<IntervalAction> self = new(TaskCreationOptions.RunContinuationsAsynchronously);
		TaskCompletionSource<bool> forkedStopReturned = new(TaskCreationOptions.RunContinuationsAsynchronously);
		using IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			AsyncAction = async token =>
			{
				if (Interlocked.Increment(ref runs) != 1)
				{
					return;
				}

				IntervalAction running = await self.Task.ConfigureAwait(false);
				using (ExecutionContext.SuppressFlow())
				{
					_ = Task.Run(async () =>
					{
						await running.StopAsync().ConfigureAwait(false);
						forkedStopReturned.TrySetResult(true);
					}, CancellationToken.None);
				}

				Task first = await Task.WhenAny(forkedStopReturned.Task, Task.Delay(runLength, CancellationToken.None)).ConfigureAwait(false);
				Volatile.Write(ref stopReturnedDuringRun, first == forkedStopReturned.Task);
			},
		});

		// Act
		self.SetResult(intervalAction);

		// Assert
		Assert.AreSame(forkedStopReturned.Task, await Task.WhenAny(forkedStopReturned.Task, Task.Delay(patience)).ConfigureAwait(false),
			$"StopAsync called from a task the action started had not returned after {patience.TotalSeconds} s.");
		Assert.IsFalse(Volatile.Read(ref stopReturnedDuringRun),
			"StopAsync called from a task the action started without its flow returned while the run was still executing.");
	}

	/// <summary>
	/// Checks that a StopAsync() called from the action's first run returned, that polling ended with
	/// no further run, and that a later StopAsync() from outside the action completes too.
	/// </summary>
	private static async Task AssertStopsFromInsideTheActionAsync(IntervalAction intervalAction, Task innerStopReturned, Func<int> runs)
	{
		TimeSpan patience = TimeSpan.FromSeconds(5);

		Assert.AreSame(innerStopReturned, await Task.WhenAny(innerStopReturned, Task.Delay(patience)).ConfigureAwait(false),
			$"StopAsync called from inside the action had not returned after {patience.TotalSeconds} s.");

		Task outerStop = intervalAction.StopAsync();
		Assert.AreSame(outerStop, await Task.WhenAny(outerStop, Task.Delay(patience)).ConfigureAwait(false),
			$"StopAsync called after the action stopped itself had not returned after {patience.TotalSeconds} s.");
		Assert.IsTrue(intervalAction.PollingTask.IsCompleted, "The polling loop was still running after the action stopped it.");

		// Several polling intervals with the action due on every one
		await Task.Delay(TimeSpan.FromMilliseconds(100)).ConfigureAwait(false);
		Assert.AreEqual(1, runs(), "The action ran again after it stopped itself.");
	}

	[TestMethod]
	public async Task RethrowExceptionsThrowsException()
	{
		// Arrange
		string exceptionMessage = "Test exception message";
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => throw new InvalidOperationException(exceptionMessage),
			IntervalType = IntervalType.FromLastStart
		};
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);
		// Act
		InvalidOperationException exception = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreEqual(exceptionMessage, exception.Message);
		intervalAction.Stop();
	}

	[TestMethod]
	public async Task RethrowExceptionsKeepsTheActionStackTrace()
	{
		// Arrange
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = ThrowFromNamedMethod,
			IntervalType = IntervalType.FromLastStart
		};
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);

		// Act
		InvalidOperationException exception = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		intervalAction.Stop();

		// Assert: `throw ex` used to reset the trace so it began at RethrowExceptions
		StringAssert.Contains(exception.StackTrace, nameof(ThrowFromNamedMethod));
	}

	[TestMethod]
	public async Task RethrowExceptionsKeepsTheSameStackTraceOnEveryCall()
	{
		// Arrange
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = ThrowFromNamedMethod,
			IntervalType = IntervalType.FromLastStart
		};
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);

		// Act
		List<string?> traces = [];
		for (int i = 0; i < 100; i++)
		{
			traces.Add(Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions).StackTrace);
		}

		intervalAction.Stop();

		// Assert: each rethrow used to capture the trace the previous one had left on the same
		// exception, adding a section per call
		int firstLength = traces[0]?.Length ?? 0;
		Assert.IsTrue(traces.TrueForAll(trace => trace?.Length == firstLength), $"Trace lengths ranged from {firstLength} to {traces.Max(trace => trace?.Length)}.");
		StringAssert.Contains(traces[^1], nameof(ThrowFromNamedMethod));
	}

	[TestMethod]
	public async Task AsyncActionRunsNeverOverlap()
	{
		// Arrange: each run awaits far longer than the interval between runs
		int running = 0;
		int maxRunning = 0;
		int started = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(20),
			AsyncAction = async _ =>
			{
				int nowRunning = Interlocked.Increment(ref running);
				Interlocked.Increment(ref started);
				InterlockedMax(ref maxRunning, nowRunning);
				await Task.Delay(200, CancellationToken.None).ConfigureAwait(false);
				Interlocked.Decrement(ref running);
			},
			IntervalType = IntervalType.FromLastCompletion
		};

		// Act
		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(1000).ConfigureAwait(false);
		intervalAction.Stop();

		// Assert: a run lasts until its task completes, so the next one waits for it
		Assert.IsGreaterThanOrEqualTo(2, Volatile.Read(ref started), "Expected the async action to run more than once.");
		Assert.AreEqual(1, Volatile.Read(ref maxRunning), "Async action runs should never overlap.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task AsyncActionFromLastCompletionMeasuresFromWhenTheWorkFinished()
	{
		// Arrange: record when each run starts and when its awaited work finishes
		TimeSpan actionInterval = TimeSpan.FromMilliseconds(100);
		List<(long Start, long Finish)> runs = [];
		Lock runsLock = new();
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = actionInterval,
			AsyncAction = async _ =>
			{
				long start = System.Diagnostics.Stopwatch.GetTimestamp();
				await Task.Delay(150, CancellationToken.None).ConfigureAwait(false);
				long finish = System.Diagnostics.Stopwatch.GetTimestamp();
				lock (runsLock)
				{
					runs.Add((start, finish));
				}
			},
			IntervalType = IntervalType.FromLastCompletion
		};

		// Act
		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(1200).ConfigureAwait(false);
		intervalAction.Stop();
		intervalAction.RethrowExceptions();

		// Assert: each run starts at least an interval after the previous one's work finished
		(long Start, long Finish)[] snapshot;
		lock (runsLock)
		{
			snapshot = [.. runs];
		}

		Assert.IsGreaterThanOrEqualTo(2, snapshot.Length, "Expected at least two completed runs.");
		for (int i = 1; i < snapshot.Length; i++)
		{
			TimeSpan gap = TimeSpan.FromTicks((long)((snapshot[i].Start - snapshot[i - 1].Finish) * ((double)TimeSpan.TicksPerSecond / System.Diagnostics.Stopwatch.Frequency)));
			Assert.IsGreaterThanOrEqualTo(actionInterval, gap, $"Run {i} started {gap.TotalMilliseconds:F0} ms after the previous run finished.");
		}
	}

	[TestMethod]
	public async Task AsyncActionExceptionAfterAwaitIsRethrown()
	{
		// Arrange
		string exceptionMessage = "Thrown after an await";
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			AsyncAction = async _ =>
			{
				await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
				throw new InvalidOperationException(exceptionMessage);
			},
			IntervalType = IntervalType.FromLastStart
		};

		// Act
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);

		// Assert: the exception reaches RethrowExceptions instead of the thread pool
		InvalidOperationException exception = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreEqual(exceptionMessage, exception.Message);
		intervalAction.Stop();
	}

	[TestMethod]
	public async Task StopCancelsTheAsyncActionToken()
	{
		// Arrange: the action waits on its token for far longer than the test
		using ManualResetEventSlim started = new();
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			AsyncAction = async cancellationToken =>
			{
				started.Set();
				await Task.Delay(TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
			},
			IntervalType = IntervalType.FromLastCompletion
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");
		Task? actionTask = intervalAction.ActionTask;
		Assert.IsNotNull(actionTask, "The action should still be running.");

		// Act
		intervalAction.Stop();

		// Assert: the run ends promptly, and giving up on cancellation is not reported as a failure
		Assert.AreSame(actionTask, await Task.WhenAny(actionTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false), "Stop should cancel the running async action.");
		Assert.IsFalse(actionTask.IsFaulted, "A run that ends because Stop cancelled it should not fault.");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task StopDoesNotRunTheAsyncActionCleanupOnTheCallersThread()
	{
		// Arrange: the action waits through ct.Register, so a cancel resumes its cleanup inline
		using ManualResetEventSlim started = new();
		using ManualResetEventSlim releaseCleanup = new();
		int cleanupThread = 0;
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			AsyncAction = async cancellationToken =>
			{
				TaskCompletionSource<bool> cancelled = new();
				using CancellationTokenRegistration registration = cancellationToken.Register(() => cancelled.TrySetCanceled(cancellationToken));
				started.Set();
				try
				{
					await cancelled.Task.ConfigureAwait(false);
				}
				catch (OperationCanceledException)
				{
					Volatile.Write(ref cleanupThread, Environment.CurrentManagedThreadId);

					// Stands in for synchronous cleanup (flush, dispose, log) that takes a while
					releaseCleanup.Wait(TimeSpan.FromSeconds(10), CancellationToken.None);
					throw;
				}
			},
		});
		Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");
		Task? actionTask = intervalAction.ActionTask;
		Assert.IsNotNull(actionTask, "The action should still be running.");

		// Act: stop from a dedicated thread, as a UI thread would. A thread-pool caller could later pick
		// up the handed-off cancel itself once it is free, which would make the thread check meaningless.
		TimeSpan stopTook = TimeSpan.Zero;
		int stopThread = 0;
		Thread stopper = new(() =>
		{
			stopThread = Environment.CurrentManagedThreadId;
			Stopwatch stopwatch = Stopwatch.StartNew();
			intervalAction.Stop();
			stopTook = stopwatch.Elapsed;
		});
		stopper.Start();
		stopper.Join();
		releaseCleanup.Set();

		// Assert
		Assert.AreSame(actionTask, await Task.WhenAny(actionTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false), "Stop should still cancel the running async action.");
		Assert.IsLessThan(TimeSpan.FromSeconds(5), stopTook, $"Expected Stop() to return without waiting for the action's cleanup, but it took {stopTook}.");
		Assert.AreNotEqual(stopThread, Volatile.Read(ref cleanupThread), "Expected the action's cleanup to run off the thread that called Stop().");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task AThrowingCancellationCallbackIsReportedRatherThanThrownFromStop()
	{
		// Arrange
		using ManualResetEventSlim started = new();
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			AsyncAction = async cancellationToken =>
			{
				using CancellationTokenRegistration registration = cancellationToken.Register(static () => throw new InvalidOperationException("callback failed"));
				started.Set();
				await Task.Delay(TimeSpan.FromHours(1), cancellationToken).ConfigureAwait(false);
			},
		});
		Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");

		// Act: neither stop throws the callback's exception
		intervalAction.Stop();
		await intervalAction.StopAsync().ConfigureAwait(false);

		// Assert: the synchronous Stop() handed the cancel off, so wait for it to be recorded
		Stopwatch stopwatch = Stopwatch.StartNew();
		InvalidOperationException? reported = null;
		while (reported is null && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
		{
			try
			{
				intervalAction.RethrowExceptions();
				await Task.Delay(10).ConfigureAwait(false);
			}
			catch (InvalidOperationException exception)
			{
				reported = exception;
			}
		}

		Assert.IsNotNull(reported, "Expected RethrowExceptions to report the cancellation callback's exception.");
		Assert.AreEqual("callback failed", reported.Message);
	}

	[TestMethod]
	[DataRow("Stop")]
	[DataRow("Dispose")]
	[DataRow("StopThenRunFinishes")]
	public async Task StopAsyncAfterAnEarlierStopWaitsForTheCancellationCallbacks(string earlierStop)
	{
		// Arrange
		using CallbackGatedAction gated = new();
		IntervalAction intervalAction = gated.Start();
		Assert.IsTrue(gated.Started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");

		// Act: an earlier stop is already cancelling the token when StopAsync is called
		if (earlierStop == "Dispose")
		{
			intervalAction.Dispose();
		}
		else
		{
			intervalAction.Stop();
		}

		Assert.IsTrue(gated.CallbackEntered.Wait(TimeSpan.FromSeconds(10)), "The cancellation callback should run.");
		if (earlierStop == "StopThenRunFinishes")
		{
			// The run has ended, but the callback the earlier stop started is still running
			await gated.ActionFinished.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
			await intervalAction.ActionTask!.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		}

		Task stopTask = intervalAction.StopAsync();

		// Assert: StopAsync waits for the callback, which outlasts the action, then reports its failure
		await gated.AssertWaitsForCallbackAsync(stopTask).ConfigureAwait(false);
		InvalidOperationException reported = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreEqual("callback failed", reported.Message);
	}

	[TestMethod]
	public async Task ConcurrentStopAsyncCallsBothWaitForTheCancellationCallbacks()
	{
		// Arrange
		using CallbackGatedAction gated = new();
		IntervalAction intervalAction = gated.Start();
		Assert.IsTrue(gated.Started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");

		// Act: whichever call's cancel loses the race must still wait for the winner's
		Task first = intervalAction.StopAsync();
		Task second = intervalAction.StopAsync();
		Assert.IsTrue(gated.CallbackEntered.Wait(TimeSpan.FromSeconds(10)), "The cancellation callback should run.");

		// Assert
		await gated.AssertWaitsForCallbackAsync(Task.WhenAny(first, second).Unwrap()).ConfigureAwait(false);
		await Task.WhenAll(first, second).ConfigureAwait(false);
		InvalidOperationException reported = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreEqual("callback failed", reported.Message);
	}

	/// <summary>
	/// An asynchronous action that ignores its token and finishes quickly, while a callback on that
	/// token blocks until released and then throws.
	/// </summary>
	private sealed class CallbackGatedAction : IDisposable
	{
		private readonly ManualResetEventSlim releaseCallback = new();

		public ManualResetEventSlim Started { get; } = new();

		public ManualResetEventSlim CallbackEntered { get; } = new();

		public TaskCompletionSource ActionFinished { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

		public IntervalAction Start() => IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			AsyncAction = async cancellationToken =>
			{
				cancellationToken.Register(() =>
				{
					CallbackEntered.Set();
					releaseCallback.Wait();
					throw new InvalidOperationException("callback failed");
				});
				Started.Set();
				await Task.Delay(TimeSpan.FromMilliseconds(50), CancellationToken.None).ConfigureAwait(false);
				ActionFinished.TrySetResult();
			},
		});

		/// <summary>
		/// Asserts that <paramref name="stopTask"/> is still waiting once the action has finished and
		/// only the callback is left, then releases the callback and waits for the stop.
		/// </summary>
		public async Task AssertWaitsForCallbackAsync(Task stopTask)
		{
			await ActionFinished.Task.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
			await Task.Delay(TimeSpan.FromMilliseconds(200)).ConfigureAwait(false);
			Assert.IsFalse(stopTask.IsCompleted, "Expected StopAsync to wait for the running cancellation callback.");

			releaseCallback.Set();
			await stopTask.WaitAsync(TimeSpan.FromSeconds(10)).ConfigureAwait(false);
		}

		public void Dispose()
		{
			releaseCallback.Set();
			releaseCallback.Dispose();
			Started.Dispose();
			CallbackEntered.Dispose();
		}
	}

	[TestMethod]
	public async Task ACancellationCallbackFailureFromBeforeARestartIsNotReportedAfterIt()
	{
		// Arrange: the first run's token callback blocks until released, then throws
		using ManualResetEventSlim started = new();
		using ManualResetEventSlim releaseCallback = new();
		using ManualResetEventSlim callbackThrowing = new();
		int runs = 0;
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(50),
			AsyncAction = async cancellationToken =>
			{
				if (Interlocked.Increment(ref runs) == 1)
				{
					using CancellationTokenRegistration registration = cancellationToken.Register(() =>
					{
						releaseCallback.Wait();
						callbackThrowing.Set();
						throw new InvalidOperationException("cleanup of the stopped run failed");
					});
					started.Set();
					try
					{
						await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
					}
					catch (OperationCanceledException)
					{
						// Expected: Stop() cancels this run, and the run should end quietly
					}
				}
			},
		});
		Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");

		// Act: restart before the stopped run's callback has finished, then let it throw
		intervalAction.Stop();
		intervalAction.Restart();
		releaseCallback.Set();
		Assert.IsTrue(callbackThrowing.Wait(TimeSpan.FromSeconds(10)), "The callback should run.");

		// Assert: the restarted instance keeps polling and reports nothing
		int runsAfterRestart = Volatile.Read(ref runs);
		Stopwatch stopwatch = Stopwatch.StartNew();
		while (stopwatch.Elapsed < TimeSpan.FromMilliseconds(500))
		{
			intervalAction.RethrowExceptions();
			await Task.Delay(10).ConfigureAwait(false);
		}

		Assert.IsGreaterThan(runsAfterRestart, Volatile.Read(ref runs), "Polling should continue after the restart.");
		await intervalAction.StopAsync().ConfigureAwait(false);
	}

	[TestMethod]
	public void StartThrowsWhenBothActionAndAsyncActionAreSet()
	{
		IntervalActionOptions options = new()
		{
			Action = () => { },
			AsyncAction = _ => Task.CompletedTask,
		};

		_ = Assert.ThrowsExactly<ArgumentException>(() => IntervalAction.Start(options));
	}

	private static void InterlockedMax(ref int target, int value)
	{
		int current = Volatile.Read(ref target);
		while (value > current)
		{
			int seen = Interlocked.CompareExchange(ref target, value, current);
			if (seen == current)
			{
				return;
			}

			current = seen;
		}
	}

	[TestMethod]
	public async Task RethrowExceptionsReportsAnActionThatThrowsAfterStop()
	{
		// Arrange: the action blocks until released, so it is still running when Stop() is called
		string exceptionMessage = "Thrown after stop";
		using ManualResetEventSlim release = new();
		using ManualResetEventSlim started = new();
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			Action = () =>
			{
				started.Set();
				release.Wait();
				throw new InvalidOperationException(exceptionMessage);
			},
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		Assert.IsTrue(started.Wait(TimeSpan.FromSeconds(10)), "The action should start.");

		// Act: stop, let the polling loop exit normally, and only then let the action throw, so no
		// later tick is left to carry the exception to the polling task
		intervalAction.Stop();
		Task pollingTask = intervalAction.PollingTask;
		Assert.AreSame(pollingTask, await Task.WhenAny(pollingTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false), "The polling loop should exit after Stop().");
		Assert.IsFalse(pollingTask.IsFaulted, "The polling loop should exit normally.");

		release.Set();
		Task? actionTask = intervalAction.ActionTask;
		Assert.IsNotNull(actionTask, "The action should still be running.");
		Assert.AreSame(actionTask, await Task.WhenAny(actionTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false), "The action should finish once released.");

		// Assert
		InvalidOperationException exception = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreEqual(exceptionMessage, exception.Message);
	}

	/// <summary>
	/// Waits until the polling loop has ended, which for an action that throws is when the loop
	/// has observed the fault and <see cref="IntervalAction.RethrowExceptions"/> has something to throw.
	/// </summary>
	/// <param name="intervalAction">The instance whose polling loop is expected to fault.</param>
	/// <returns>A task that completes once the polling loop has ended.</returns>
	/// <remarks>
	/// An exception reaches the polling task in three hops: one tick starts the action on the
	/// thread pool, the action faults, and a later tick sees the faulted task and throws. That is
	/// at least one polling interval plus two thread pool dispatches, none of which a fixed delay
	/// can bound; a slow runner (macOS CI) took longer than the 30 ms the test used to allow.
	/// Waiting on the task itself is exact, and the timeout only turns a hang into a failure.
	/// </remarks>
	private static async Task WaitForPollingToFaultAsync(IntervalAction intervalAction)
	{
		Task pollingTask = intervalAction.PollingTask;
		Task finished = await Task.WhenAny(pollingTask, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false);
		Assert.AreSame(pollingTask, finished, "The polling loop should fault after the action throws.");
	}

	[TestMethod]
	public async Task RethrowExceptionsReportsActionThrowingTaskCanceledException()
	{
		// Arrange: HttpClient reports a timeout as TaskCanceledException, which is an
		// OperationCanceledException, and an async method that ends with one is Canceled, not Faulted
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => throw new TaskCanceledException("http timeout"),
			IntervalType = IntervalType.FromLastStart
		};
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);

		// Act
		TaskCanceledException exception = Assert.ThrowsExactly<TaskCanceledException>(intervalAction.RethrowExceptions);
		intervalAction.Stop();

		// Assert
		Assert.AreEqual("http timeout", exception.Message);
	}

	[TestMethod]
	public async Task RethrowExceptionsReportsAsyncActionThrowingTaskCanceledException()
	{
		// Arrange: the action's own timeout, not a cancellation that Stop() asked for
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			AsyncAction = async _ =>
			{
				await Task.Yield();
				throw new TaskCanceledException("http timeout");
			},
			IntervalType = IntervalType.FromLastStart
		};
		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);

		// Act
		TaskCanceledException exception = Assert.ThrowsExactly<TaskCanceledException>(intervalAction.RethrowExceptions);
		intervalAction.Stop();

		// Assert
		Assert.AreEqual("http timeout", exception.Message);
	}

	private static void ThrowFromNamedMethod() => throw new InvalidOperationException("Thrown from a named method");

	[TestMethod]
	public async Task RestartResumesPollingAfterActionThrows()
	{
		// Arrange: the action throws on its first invocation only, so if polling really resumes
		// the counter keeps climbing afterwards.
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () =>
			{
				if (Interlocked.Increment(ref counter) == 1)
				{
					throw new InvalidOperationException("Test exception message");
				}
			},
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);

		// Let the throw happen and the polling loop observe it.
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);
		_ = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);

		int countAtFault = Volatile.Read(ref counter);

		// Act: the documented recovery — observe the failure, then restart.
		await intervalAction.RestartAsync().ConfigureAwait(false);
		await Task.Delay(200).ConfigureAwait(false);
		intervalAction.Stop();

		// Assert
		Assert.IsGreaterThan(countAtFault, Volatile.Read(ref counter), "Polling should resume after a restart following an action exception.");

		// The restart replaced the faulted polling task, so nothing stale is left to rethrow.
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	[DataRow(IntervalType.FromLastCompletion)]
	[DataRow(IntervalType.FromLastStart)]
	public async Task FailedRunStillCountsTowardTheIntervalAfterRestart(IntervalType intervalType)
	{
		// Arrange: an action that always fails, with an interval far longer than the test
		int runs = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			IntervalType = intervalType,
			Action = () =>
			{
				Interlocked.Increment(ref runs);
				throw new InvalidOperationException("Test exception message");
			},
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);
		_ = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);

		// Act: the documented recovery, which must not let the failing action run again before the interval
		await intervalAction.RestartAsync().ConfigureAwait(false);
		await Task.Delay(200).ConfigureAwait(false);
		intervalAction.Stop();

		// Assert
		Assert.AreEqual(1, Volatile.Read(ref runs), "A failed run should still count toward the action interval.");
	}

	[TestMethod]
	[DataRow(IntervalType.FromLastCompletion)]
	[DataRow(IntervalType.FromLastStart)]
	public async Task FailedAsyncRunStillCountsTowardTheIntervalAfterRestart(IntervalType intervalType)
	{
		// Arrange: an async action that always fails, with an interval far longer than the test
		int runs = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromHours(1),
			IntervalType = intervalType,
			AsyncAction = async _ =>
			{
				Interlocked.Increment(ref runs);
				await Task.Yield();
				throw new InvalidOperationException("Test exception message");
			},
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);
		_ = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);

		// Act
		await intervalAction.RestartAsync().ConfigureAwait(false);
		await Task.Delay(200).ConfigureAwait(false);
		intervalAction.Stop();

		// Assert
		Assert.AreEqual(1, Volatile.Read(ref runs), "A failed async run should still count toward the action interval.");
	}

	[TestMethod]
	public async Task RestartDoesNotRethrowTheStaleActionException()
	{
		// Arrange
		string exceptionMessage = "Test exception message";
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => throw new InvalidOperationException(exceptionMessage),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await WaitForPollingToFaultAsync(intervalAction).ConfigureAwait(false);
		_ = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);

		// Act & Assert: restarting must not surface the exception that already killed the old loop,
		// even though this action goes on throwing — the restart itself has to complete.
		await intervalAction.RestartAsync().ConfigureAwait(false);

		intervalAction.Stop();
	}

	[TestMethod]
	public async Task ConcurrentRestartsLeaveTheInstancePolling()
	{
		// Arrange
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);

		// Act: restart from several threads at once. Restarts are chained rather than interleaved,
		// so every one of these completes and the last one leaves a running loop behind.
		await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(intervalAction.RestartAsync))).ConfigureAwait(false);

		int countAfterRestarts = Volatile.Read(ref counter);
		await Task.Delay(200).ConfigureAwait(false);
		intervalAction.Stop();
		await intervalAction.PollingTask.ConfigureAwait(false);

		// Assert: the instance is still polling, and Stop still ends the loop it names.
		Assert.IsGreaterThan(countAfterRestarts, Volatile.Read(ref counter), "The instance should still be polling after concurrent restarts.");
		Assert.IsTrue(intervalAction.PollingTask.IsCompleted, "Stop should end the polling task the instance names.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task RestartAsyncDoesNotWaitOutThePollingInterval()
	{
		// Arrange: a polling interval far longer than a restart should take
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromSeconds(5),
			ActionInterval = TimeSpan.Zero,
			Action = () => { },
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(100).ConfigureAwait(false);
		Task oldPollingTask = intervalAction.PollingTask;

		// Act: the old loop is asleep in its delay, which the restart used to wait out
		System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
		await intervalAction.RestartAsync().ConfigureAwait(false);
		stopwatch.Stop();

		// Assert
		Assert.IsLessThan(TimeSpan.FromSeconds(1), stopwatch.Elapsed, $"RestartAsync took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");
		Assert.IsTrue(oldPollingTask.IsCompleted, "The old loop should have exited before the restart completed.");
		Assert.IsFalse(oldPollingTask.IsFaulted, "Cancelling the old loop's delay should end it normally, not fault it.");

		intervalAction.Stop();
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public void RestartDoesNotWaitOutThePollingInterval()
	{
		// Arrange
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromSeconds(5),
			ActionInterval = TimeSpan.Zero,
			Action = () => { },
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);

		// Once the first run has finished, the loop is asleep in its delay
		Assert.IsTrue(SpinWait.SpinUntil(() => intervalAction.ActionTask is { IsCompleted: true }, TimeSpan.FromSeconds(10)), "The first run should finish.");

		// Act: the synchronous form blocks its caller, typically a UI thread, for as long as the restart takes
		intervalAction.Stop();
		System.Diagnostics.Stopwatch stopwatch = System.Diagnostics.Stopwatch.StartNew();
		intervalAction.Restart();
		stopwatch.Stop();

		// Assert
		Assert.IsLessThan(TimeSpan.FromSeconds(1), stopwatch.Elapsed, $"Restart took {stopwatch.Elapsed.TotalMilliseconds:F0} ms.");

		intervalAction.Stop();
		Assert.IsTrue(intervalAction.PollingTask.Wait(TimeSpan.FromSeconds(1)), "Stop should end the loop without waiting out its delay.");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task ZeroIntervalExecutesQuickly()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(40).ConfigureAwait(false);
		intervalAction.Stop();
		Assert.IsGreaterThan(0, counter, $"Expected at least one execution, got {counter}.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task NegativeIntervalNeverExecutes()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(-1),
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(50).ConfigureAwait(false);
		intervalAction.Stop();
		Assert.AreEqual(0, counter, $"Expected zero executions for negative interval, got {counter}.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task StopIsIdempotent()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastStart
		};

		IntervalAction intervalAction = IntervalAction.Start(options);
		await Task.Delay(40).ConfigureAwait(false);
		intervalAction.Stop();
		await intervalAction.PollingTask.ConfigureAwait(false);
		int countAfterFirstStop = counter;

		// Call Stop again; should not throw and should not resume execution
		intervalAction.Stop();
		await Task.Delay(30).ConfigureAwait(false);
		Assert.AreEqual(countAfterFirstStop, counter, "Stop should be idempotent and prevent further executions.");

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public void IntervalActionIsDisposable() =>
		Assert.IsTrue(typeof(IDisposable).IsAssignableFrom(typeof(IntervalAction)), "Expected IntervalAction to implement IDisposable, so using and the analyzers can catch a forgotten Stop().");

	[TestMethod]
	public async Task NoRunStartsAfterDispose()
	{
		int counter = 0;
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.Zero,
			Action = () => Interlocked.Increment(ref counter),
		});

		await Task.Delay(100).ConfigureAwait(false);
		intervalAction.Dispose();

		// A run that had already begun when Dispose was called may still finish. The action returns
		// at once, so waiting a few polling intervals is enough for it to have done so.
		await Task.Delay(50).ConfigureAwait(false);
		int countAfterDispose = Volatile.Read(ref counter);
		Assert.IsGreaterThan(0, countAfterDispose, "Expected the action to have run before it was disposed.");

		await Task.Delay(200).ConfigureAwait(false);
		Assert.AreEqual(countAfterDispose, Volatile.Read(ref counter), "Expected no run to start after Dispose.");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task RestartAfterDisposeThrows()
	{
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = static () => { },
		});

		intervalAction.Dispose();

		Assert.ThrowsExactly<ObjectDisposedException>(intervalAction.Restart);
		await Assert.ThrowsExactlyAsync<ObjectDisposedException>(intervalAction.RestartAsync).ConfigureAwait(false);
	}

	[TestMethod]
	public void DisposeIsIdempotent()
	{
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(10),
			ActionInterval = TimeSpan.FromMilliseconds(10),
			Action = static () => { },
		});

		intervalAction.Dispose();
		intervalAction.Dispose();
		intervalAction.Stop();

		Assert.ThrowsExactly<ObjectDisposedException>(intervalAction.Restart, "Expected the instance to stay disposed after repeated Dispose and Stop calls.");
	}

	[TestMethod]
	public async Task SettingTheWallClockBackDoesNotDelayTheNextRun()
	{
		int counter = 0;
		IntervalActionOptions options = new()
		{
			// Long enough that the loop runs the action once and then leaves TryRun to the test.
			PollingInterval = TimeSpan.FromHours(1),
			ActionInterval = TimeSpan.FromMilliseconds(50),
			Action = () => Interlocked.Increment(ref counter),
			IntervalType = IntervalType.FromLastCompletion
		};

		IntervalAction intervalAction = IntervalAction.Start(options);

		// Wait for the first run to finish, so it has recorded when it ran. The loop then sits in its
		// hour-long delay, and stopping it now keeps it from ever calling TryRun again.
		DateTimeOffset deadline = DateTimeOffset.Now.AddSeconds(10);
		while (intervalAction.ActionTask is not { IsCompleted: true } && DateTimeOffset.Now < deadline)
		{
			await Task.Delay(10).ConfigureAwait(false);
		}

		intervalAction.Stop();
		Assert.AreEqual(1, counter, "Expected the first run to have happened.");

		// This is where a wall clock that has just been set back an hour puts the last run: an hour
		// ahead of now. Only wall-clock time moves when the clock is set, so this is the whole of what
		// a clock change does to the instance.
		intervalAction.LastRunTime = DateTimeOffset.Now.AddHours(1);

		await Task.Delay(options.ActionInterval * 3).ConfigureAwait(false);

		Assert.IsTrue(intervalAction.TryRun(), "Expected the action to run once its interval had passed, whatever the wall clock says.");
	}

	[TestMethod]
	public async Task FromLastStartRecordsTheRunAtTheMomentItWasJudgedDue()
	{
		IntervalAction intervalAction = StartIdle(IntervalType.FromLastStart, out _);

		// The tick reads the clock first; anything that reads it afterwards, as a run picked up late
		// by the thread pool would, sees time has moved on
		const long claimedAt = 1_000_000;
		long reads = 0;
		intervalAction.GetTimestamp = () => Interlocked.Increment(ref reads) == 1 ? claimedAt : claimedAt + Stopwatch.Frequency;

		Assert.IsTrue(intervalAction.TryRun(), "Expected the run to be due.");
		await intervalAction.ActionTask!.ConfigureAwait(false);

		Assert.AreEqual(claimedAt, intervalAction.LastRunTimestamp, "Expected the run to be recorded as starting when the tick judged it due, not when the thread pool got to it.");
	}

	[TestMethod]
	public void ARunIsDueOnceTheActionIntervalHasPassed()
	{
		IntervalAction intervalAction = StartIdle(IntervalType.FromLastCompletion, out TimeSpan actionInterval);

		const long lastRun = 1_000_000;
		long intervalTicks = (long)(actionInterval.TotalSeconds * Stopwatch.Frequency);
		intervalAction.LastRunTimestamp = lastRun;

		intervalAction.GetTimestamp = () => lastRun + (intervalTicks / 2);
		Assert.IsFalse(intervalAction.TryRun(), "Expected the run not to be due halfway through the interval.");

		intervalAction.GetTimestamp = () => lastRun + intervalTicks;
		Assert.IsTrue(intervalAction.TryRun(), "Expected a tick that lands exactly on the interval to run the action, not wait for the next tick.");
	}

	[TestMethod]
	[DataRow(IntervalType.FromLastCompletion)]
	[DataRow(IntervalType.FromLastStart)]
	public void ChangeIntervalAppliesToTheNextPollMeasuredFromTheLastRun(IntervalType intervalType)
	{
		IntervalAction intervalAction = StartIdle(intervalType, out TimeSpan actionInterval);

		const long lastRun = 1_000_000;
		long intervalTicks = (long)(actionInterval.TotalSeconds * Stopwatch.Frequency);
		intervalAction.LastRunTimestamp = lastRun;
		intervalAction.GetTimestamp = () => lastRun + (intervalTicks / 2);

		Assert.IsFalse(intervalAction.TryRun(), "Expected the run not to be due halfway through the original interval.");

		intervalAction.ChangeInterval(actionInterval / 4);
		Assert.IsTrue(intervalAction.TryRun(), "Expected a shorter interval that has already passed since the last run to make the run due.");
	}

	[TestMethod]
	public void ChangeIntervalToALongerIntervalHoldsOffARunThatWasDue()
	{
		IntervalAction intervalAction = StartIdle(IntervalType.FromLastCompletion, out TimeSpan actionInterval);

		const long lastRun = 1_000_000;
		long intervalTicks = (long)(actionInterval.TotalSeconds * Stopwatch.Frequency);
		intervalAction.LastRunTimestamp = lastRun;
		intervalAction.GetTimestamp = () => lastRun + intervalTicks;

		intervalAction.ChangeInterval(actionInterval * 2);
		Assert.IsFalse(intervalAction.TryRun(), "Expected the longer interval to hold off a run the original interval had made due.");
	}

	[TestMethod]
	public async Task ChangeIntervalSpeedsUpARunningAction()
	{
		int counter = 0;
		using IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(20),
			ActionInterval = TimeSpan.FromHours(1),
			Action = () => Interlocked.Increment(ref counter),
		});

		// The first run is due at once. After it, an hour-long interval would hold off every other.
		Stopwatch stopwatch = Stopwatch.StartNew();
		while (Volatile.Read(ref counter) < 1 && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
		{
			await Task.Delay(10).ConfigureAwait(false);
		}

		intervalAction.ChangeInterval(TimeSpan.FromMilliseconds(20));

		while (Volatile.Read(ref counter) < 3 && stopwatch.Elapsed < TimeSpan.FromSeconds(10))
		{
			await Task.Delay(10).ConfigureAwait(false);
		}

		await intervalAction.StopAsync().ConfigureAwait(false);
		Assert.IsGreaterThanOrEqualTo(3, counter, $"Expected the shorter interval to take effect while running, but the action ran {counter} time(s).");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	[DataRow(IntervalType.FromLastStart, 0)]
	[DataRow(IntervalType.FromLastStart, 20)]
	[DataRow(IntervalType.FromLastCompletion, 0)]
	[DataRow(IntervalType.FromLastCompletion, 5)]
	[DataRow(IntervalType.FromLastCompletion, 20)]
	public async Task EqualPollingAndActionIntervalsSkipNoTicks(IntervalType intervalType, int workMilliseconds)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		ConcurrentQueue<long> runTimes = new();
		// Long enough that a timer oversleeping by a few hundred milliseconds, as busy CI runners do
		// (macOS runners add 100-300 ms per cycle), stays under the 1.5x bound, while a skipped tick
		// (about twice the interval) still exceeds it
		TimeSpan interval = TimeSpan.FromMilliseconds(1000);

		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = interval,
			ActionInterval = interval,
			IntervalType = intervalType,
			Action = () =>
			{
				runTimes.Enqueue(stopwatch.ElapsedMilliseconds);
				Thread.Sleep(workMilliseconds);
			},
		});

		await Task.Delay(interval * 8).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);
		intervalAction.RethrowExceptions();

		long[] times = [.. runTimes];
		long longestGap = times.Zip(times.Skip(1), static (earlier, later) => later - earlier).Max();
		Assert.IsLessThan(interval.TotalMilliseconds * 1.5, longestGap, $"Expected the action to run every {interval.TotalMilliseconds} ms without skipping a tick, but runs were at {string.Join(", ", times)} ms.");
	}

	[TestMethod]
	[DataRow(0, 600)]
	[DataRow(200, 500)]
	public async Task ShortActionIntervalKeepsToThePollingGridInFromLastCompletion(int actionIntervalMilliseconds, int workMilliseconds)
	{
		Stopwatch stopwatch = Stopwatch.StartNew();
		ConcurrentQueue<long> runTimes = new();
		// The action interval plus the run time fits inside one polling interval, so every tick should
		// find the run due. Slipping by the run time each cycle would put the gaps at 1.5x-1.6x the interval.
		// A whole second keeps the 1.25x bound clear of the 100-150 ms a macOS runner's timer oversleeps by
		TimeSpan interval = TimeSpan.FromMilliseconds(1000);

		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = interval,
			ActionInterval = TimeSpan.FromMilliseconds(actionIntervalMilliseconds),
			IntervalType = IntervalType.FromLastCompletion,
			Action = () =>
			{
				runTimes.Enqueue(stopwatch.ElapsedMilliseconds);
				Thread.Sleep(workMilliseconds);
			},
		});

		await Task.Delay(interval * 8).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);
		intervalAction.RethrowExceptions();

		long[] times = [.. runTimes];
		long longestGap = times.Zip(times.Skip(1), static (earlier, later) => later - earlier).Max();
		Assert.IsLessThan(interval.TotalMilliseconds * 1.25, longestGap, $"Expected the action to run every {interval.TotalMilliseconds} ms, not every {interval.TotalMilliseconds} ms plus its run time, but runs were at {string.Join(", ", times)} ms.");
	}

	[TestMethod]
	public async Task RestartAsyncOfAStoppedInstanceCompletesSynchronously()
	{
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromHours(1),
			ActionInterval = TimeSpan.FromHours(1),
			Action = static () => { },
		});
		await intervalAction.StopAsync().ConfigureAwait(false);

		// Nothing is left to wait for, so the restart must not hop to the thread pool to find that out
		Task restart = intervalAction.RestartAsync();
		bool completedSynchronously = restart.IsCompleted;
		await restart.ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);

		Assert.IsTrue(completedSynchronously, "Expected RestartAsync() of a stopped instance whose loop has finished to complete before returning.");
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public void StartReturnsWhileTheThreadPoolIsStarved()
	{
		ThreadPool.GetMinThreads(out int minWorkers, out _);
		ThreadPool.GetMaxThreads(out int maxWorkers, out _);
		int workers = Math.Min(maxWorkers, Math.Max(minWorkers, Environment.ProcessorCount));
		using ManualResetEventSlim release = new(false);
		using CountdownEvent blocked = new(workers);
		IntervalAction? intervalAction = null;
		try
		{
			// Hold every worker the pool keeps without injecting more, so queued work waits for injection
			for (int i = 0; i < workers; i++)
			{
				ThreadPool.UnsafeQueueUserWorkItem(_ =>
				{
					blocked.Signal();
					release.Wait();
				}, null);
			}

			Assert.IsTrue(blocked.Wait(TimeSpan.FromSeconds(30)), "Expected the blocking work items to occupy the pool's workers.");

			Stopwatch stopwatch = Stopwatch.StartNew();
			intervalAction = IntervalAction.Start(new()
			{
				PollingInterval = TimeSpan.FromHours(1),
				ActionInterval = TimeSpan.FromHours(1),
				Action = static () => { },
			});
			stopwatch.Stop();

			Assert.IsLessThan(200, stopwatch.ElapsedMilliseconds, $"Expected Start() not to wait for thread-pool work, but it took {stopwatch.ElapsedMilliseconds} ms with every worker busy.");
		}
		finally
		{
			release.Set();
			intervalAction?.StopAsync().Wait(CancellationToken.None);
		}

		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task ContinueOnExceptionKeepsRunningAndReportsTheFailureOnce()
	{
		int runs = 0;
		ConcurrentQueue<Exception> reported = new();
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(20),
			ActionInterval = TimeSpan.FromMilliseconds(100),
			ContinueOnException = true,
			OnException = reported.Enqueue,
			Action = () =>
			{
				if (Interlocked.Increment(ref runs) == 2)
				{
					throw new InvalidOperationException("transient");
				}
			},
		});

		await Task.Delay(1500).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);

		Assert.IsGreaterThanOrEqualTo(6, runs, $"Expected the action to keep running after its failed run, but it ran {runs} times.");
		Assert.HasCount(1, reported);
		Assert.AreEqual("transient", reported.Single().Message);

		// The failure was handed to OnException and polling went on, so there is nothing left to rethrow
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task ContinueOnExceptionKeepsRunningAnAsyncActionThatTimesOut()
	{
		int runs = 0;
		ConcurrentQueue<Exception> reported = new();
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(20),
			ActionInterval = TimeSpan.FromMilliseconds(100),
			ContinueOnException = true,
			OnException = reported.Enqueue,
			AsyncAction = async _ =>
			{
				await Task.Yield();
				if (Interlocked.Increment(ref runs) == 1)
				{
					throw new TaskCanceledException("http timeout");
				}
			},
		});

		await Task.Delay(1500).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);

		Assert.IsGreaterThanOrEqualTo(6, runs, $"Expected the action to keep running after its failed run, but it ran {runs} times.");
		Assert.HasCount(1, reported);
		Assert.IsInstanceOfType<TaskCanceledException>(reported.Single());
		intervalAction.RethrowExceptions();
	}

	[TestMethod]
	public async Task OnExceptionWithoutContinueReportsTheFailureAndPollingStops()
	{
		int runs = 0;
		ConcurrentQueue<Exception> reported = new();
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(20),
			ActionInterval = TimeSpan.FromMilliseconds(100),
			OnException = reported.Enqueue,
			Action = () =>
			{
				if (Interlocked.Increment(ref runs) == 2)
				{
					throw new InvalidOperationException("transient");
				}
			},
		});

		await Task.Delay(1500).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);

		Assert.AreEqual(2, runs, "Expected polling to stop after the failed run, as it does by default.");
		Assert.HasCount(1, reported);
		InvalidOperationException rethrown = Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
		Assert.AreSame(reported.Single(), rethrown);
	}

	[TestMethod]
	public async Task ByDefaultAFailedRunEndsPolling()
	{
		int runs = 0;
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromMilliseconds(20),
			ActionInterval = TimeSpan.FromMilliseconds(100),
			Action = () =>
			{
				if (Interlocked.Increment(ref runs) == 2)
				{
					throw new InvalidOperationException("transient");
				}
			},
		});

		await Task.Delay(1500).ConfigureAwait(false);
		await intervalAction.StopAsync().ConfigureAwait(false);

		Assert.AreEqual(2, runs, "Expected polling to stop after the failed run.");
		Assert.ThrowsExactly<InvalidOperationException>(intervalAction.RethrowExceptions);
	}

	/// <summary>
	/// Starts an instance whose polling loop runs the action once and then leaves <see cref="IntervalAction.TryRun()"/> to the test.
	/// </summary>
	private static IntervalAction StartIdle(IntervalType intervalType, out TimeSpan actionInterval)
	{
		actionInterval = TimeSpan.FromSeconds(1);
		IntervalAction intervalAction = IntervalAction.Start(new()
		{
			PollingInterval = TimeSpan.FromHours(1),
			ActionInterval = actionInterval,
			IntervalType = intervalType,
			Action = static () => { },
		});

		// Stopping keeps the loop, now in its hour-long delay, from ever calling TryRun again. The
		// first run it dispatched may still be in flight, so wait it out before the test takes over.
		intervalAction.StopAsync().Wait(CancellationToken.None);
		intervalAction.ActionTask = null;
		intervalAction.LastRunTimestamp = null;
		return intervalAction;
	}
}
