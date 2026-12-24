// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.IntervalAction;

using System.Diagnostics;
using System.Runtime.ExceptionServices;

/// <summary>
/// Represents an action that is executed at specified intervals.
/// Provides options for the interval type, which can be measured from the last completion or start time of the action.
///
/// NOTE: Tasks will not be started if the previous task is still running to prevent overlapping executions.
/// If the task is still running when the interval is reached, the new task will be started on the next TryRun call after the previous task completes.
///
/// The polling loop keeps the instance alive, so one that is no longer referenced still runs its action:
/// call <see cref="Dispose"/>, or <see cref="Stop"/>, when it is no longer needed.
/// </summary>
public sealed class IntervalAction : IDisposable
{
	/// <summary>
	/// Gets or sets the last run time of the action, as wall-clock time.
	/// </summary>
	/// <remarks>
	/// For reporting only. Scheduling measures from <see cref="LastRunTimestamp"/>, because the wall
	/// clock can be set back, and a last run that appears to lie in the future would hold the action
	/// off for as long as the clock moved.
	/// </remarks>
	internal DateTimeOffset LastRunTime { get; set; } = DateTimeOffset.MinValue;

	/// <summary>
	/// Gets or sets the <see cref="Stopwatch"/> timestamp of the last run, or <see langword="null"/>
	/// if the action has not run yet.
	/// </summary>
	internal long? LastRunTimestamp { get; set; }

	/// <summary>
	/// Gets or sets the monotonic clock scheduling reads, in <see cref="Stopwatch"/> ticks.
	/// </summary>
	/// <remarks>Replaceable so tests can decide exactly what each read returns.</remarks>
	internal Func<long> GetTimestamp { get; set; } = Stopwatch.GetTimestamp;

	/// <summary>
	/// Gets or sets the real <see cref="Stopwatch"/> timestamp at which the last FromLastCompletion run
	/// finished, or <see langword="null"/> if none has.
	/// </summary>
	/// <remarks>
	/// Read by the polling wait, which sleeps on the real clock, so it is kept apart from
	/// <see cref="LastRunTimestamp"/>, which comes from the replaceable <see cref="GetTimestamp"/>.
	/// </remarks>
	internal long? LastCompletionTimestamp { get; set; }

	/// <summary>
	/// The shortest polling interval <see cref="Task.Delay(TimeSpan)"/> waits out rather than truncating to zero.
	/// </summary>
	private static readonly TimeSpan MinimumPollingInterval = TimeSpan.FromMilliseconds(1);

	/// <summary>
	/// The longest polling interval <see cref="Task.Delay(TimeSpan)"/> accepts on every target framework.
	/// </summary>
	private static readonly TimeSpan MaximumPollingInterval = TimeSpan.FromMilliseconds(int.MaxValue);

	/// <summary>
	/// Gets the polling interval for checking the action's status and attempting to start the action.
	/// </summary>
	private TimeSpan PollingInterval { get; init; } = TimeSpan.FromSeconds(1);

	/// <summary>
	/// Gets or sets the task responsible for polling the action's status.
	/// </summary>
	internal Task PollingTask { get; set; } = Task.CompletedTask;

	/// <summary>
	/// Gets or sets the task representing the action being executed.
	/// </summary>
	internal Task? ActionTask { get; set; }

	/// <summary>
	/// The <see cref="ActionTask"/> of the asynchronous run whose code is executing on the current
	/// asynchronous flow, or <see langword="null"/> outside any such run.
	/// </summary>
	/// <remarks>
	/// <para>
	/// <see cref="StopAsync"/> reads it to tell when it is being called from the very run it would
	/// wait for, which could then never finish (ktsu-dev/IntervalAction#103). It holds the run's task
	/// rather than the instance, so work the action leaves behind, which inherits the value, is not
	/// mistaken for a later run of the same instance.
	/// </para>
	/// <para>
	/// Work the asynchronous action forks while the run is in flight inherits the value too, and
	/// nothing tells it apart from the run's own flow, which resumes on arbitrary threads. Such work
	/// is treated as the run (ktsu-dev/IntervalAction#108). Synchronous runs use
	/// <see cref="currentSynchronousRun"/> instead, which forked work does not inherit.
	/// </para>
	/// </remarks>
	private static readonly AsyncLocal<Task?> CurrentRun = new();

	/// <summary>
	/// The <see cref="ActionTask"/> of the synchronous run whose <see cref="Action"/> is executing on
	/// the current thread, or <see langword="null"/> outside one.
	/// </summary>
	/// <remarks>
	/// A synchronous run that waits on <see cref="StopAsync"/> always does so on the thread running
	/// <see cref="Action"/>, so a marker set only around that call identifies it exactly. Unlike
	/// <see cref="CurrentRun"/>, it does not flow into a task the action starts, so such a task's
	/// <see cref="StopAsync"/> waits for the run (ktsu-dev/IntervalAction#108).
	/// </remarks>
	[ThreadStatic]
	private static Task? currentSynchronousRun;

	/// <summary>Sets <see cref="currentSynchronousRun"/> for the current thread.</summary>
	/// <param name="run">The run to record, or <see langword="null"/> to clear it.</param>
	/// <returns>The value it replaced, for restoring once the run's <see cref="Action"/> returns.</returns>
	private static Task? SetCurrentSynchronousRun(Task? run)
	{
		Task? previous = currentSynchronousRun;
		currentSynchronousRun = run;
		return previous;
	}

	/// <summary>
	/// Gets or sets a value indicating whether polling should continue.
	/// </summary>
	internal bool ShouldPoll { get; set; }

	/// <summary>
	/// Gets the action to be executed at each interval.
	/// </summary>
	private Action Action { get; init; } = null!;

	/// <summary>
	/// Gets the asynchronous action to be executed at each interval in place of <see cref="Action"/>,
	/// or <see langword="null"/> if a synchronous action was given.
	/// </summary>
	private Func<CancellationToken, Task>? AsyncAction { get; init; }

	/// <summary>
	/// Gets or sets the cancellation source handed to the running <see cref="AsyncAction"/>, which
	/// <see cref="Stop"/> cancels, or <see langword="null"/> when no asynchronous run is in flight.
	/// </summary>
	/// <remarks>
	/// Only read, cancelled or replaced while holding <see cref="Lock"/>. A run takes it out of this
	/// property before disposing it, so a cancel never meets a disposed source.
	/// </remarks>
	private CancellationTokenSource? ActionCancellation { get; set; }

	/// <summary>
	/// Gets or sets the most recent cancel <see cref="StopCore"/> handed to the thread pool, or
	/// <see langword="null"/> before the first. Only read or set while holding <see cref="Lock"/>.
	/// </summary>
	/// <remarks>
	/// Cancelling a source whose cancellation was already requested returns at once, without waiting
	/// for the callbacks the first cancel is still running, and a run can finish while those callbacks
	/// are still going. A later stop therefore waits on this task, rather than queuing a cancel of its
	/// own or waiting on nothing, so it does not return while the callbacks are running or before a
	/// failure they throw is recorded (ktsu-dev/IntervalAction#122). It never faults.
	/// </remarks>
	private Task? ActionCancellationTask { get; set; }

	/// <summary>
	/// Gets or sets the source <see cref="ActionCancellationTask"/> cancels, while it is still
	/// <see cref="ActionCancellation"/>. Only read or set while holding <see cref="Lock"/>.
	/// </summary>
	private CancellationTokenSource? CancellingSource { get; set; }

	/// <summary>
	/// Gets or sets the interval at which the action should be executed.
	/// </summary>
	/// <remarks>
	/// Only read or set while holding <see cref="Lock"/>, because <see cref="ChangeInterval"/> can
	/// replace it while the polling loop is running.
	/// </remarks>
	private TimeSpan ActionInterval { get; set; }

	/// <summary>
	/// Gets the type of interval measurement for the action, either from the last completion or start time of the action.
	/// </summary>
	private IntervalType IntervalType { get; init; }

	/// <summary>
	/// Gets the callback a failed run reports its exception to, or <see langword="null"/>.
	/// </summary>
	private Action<Exception>? OnException { get; init; }

	/// <summary>
	/// Gets whether polling goes on after a failed run, instead of the next tick rethrowing its exception.
	/// </summary>
	private bool ContinueOnException { get; init; }

	private Lock Lock { get; } = new();

	/// <summary>
	/// Gets or sets the capture of the failure most recently rethrown.
	/// </summary>
	/// <remarks>
	/// <see cref="ExceptionDispatchInfo.Capture"/> snapshots the exception's trace as it stands, and
	/// a stored failure is the same object on every rethrow, so capturing it afresh each time would
	/// fold every earlier rethrow into the snapshot and grow the trace by a section per call. Reusing
	/// one capture per failure keeps the trace the same on every call.
	/// </remarks>
	private ExceptionDispatchInfo? RethrownFailure { get; set; }

	/// <summary>
	/// Gets or sets the exception a callback on the asynchronous action's token threw when
	/// <see cref="Stop"/> cancelled it, or <see langword="null"/>. Only read or set while holding
	/// <see cref="Lock"/>.
	/// </summary>
	/// <remarks>
	/// The cancel runs on the thread pool, where nothing would see the exception, so it is kept for
	/// <see cref="RethrowExceptions"/>. A restart discards it, as it does a failed run.
	/// </remarks>
	private Exception? CancellationFailure { get; set; }

	/// <summary>
	/// Gets or sets how many restarts have started a polling loop. Only read or set while holding
	/// <see cref="Lock"/>.
	/// </summary>
	/// <remarks>
	/// <see cref="StopCore"/> records this alongside the cancel it hands to the thread pool, and
	/// <see cref="CancelAction"/> keeps a callback's failure only while it is unchanged. Otherwise a
	/// restart that came before the stopped run's callbacks finished would discard the failure too
	/// early, and the failure would then land on the new, healthy loop (ktsu-dev/IntervalAction#118).
	/// </remarks>
	private long RestartCount { get; set; }

	/// <summary>
	/// Gets or sets the most recent restart, which the next restart waits on before it begins.
	/// </summary>
	/// <remarks>
	/// <see cref="RestartAsync"/> reads <see cref="ShouldPoll"/>, stops, awaits the old polling task
	/// and only then assigns a new one, re-taking <see cref="Lock"/> at each step rather than holding
	/// it across the awaits. Two callers could therefore pass the same checks and each start a polling
	/// loop, leaving the first running unreferenced against the same <see cref="ActionTask"/> field —
	/// which is the overlap the class documents that it prevents. Chaining restarts through this task
	/// serializes them without holding a lock over an await.
	/// </remarks>
	private Task RestartGate { get; set; } = Task.CompletedTask;

	/// <summary>
	/// Gets or sets how many times <see cref="Stop"/> has been called.
	/// </summary>
	/// <remarks>
	/// A restart records this when it is requested and re-enables polling only if it is unchanged
	/// once the restart's awaits have finished. Without it, a <see cref="Stop"/> that arrives while a
	/// <see cref="RestartAsync"/> is still waiting would be overwritten when the restart sets
	/// <see cref="ShouldPoll"/>, and the action would keep running after the caller stopped it.
	/// </remarks>
	private long StopGeneration { get; set; }

	/// <summary>
	/// Gets or sets the cancellation source of the running polling loop, or <see langword="null"/>
	/// when no loop is running.
	/// </summary>
	/// <remarks>
	/// The loop spends nearly all its time in <c>Task.Delay(PollingInterval)</c>. Clearing
	/// <see cref="ShouldPoll"/> alone leaves it there until the delay runs out, so a restart, which
	/// waits for the old loop to exit, could block for up to a whole polling interval. Cancelling
	/// this ends the delay at once. Only read, cancelled or replaced while holding <see cref="Lock"/>,
	/// and the loop takes it out of this property before disposing it, so a cancel never meets a
	/// disposed source.
	/// </remarks>
	private CancellationTokenSource? PollingCancellation { get; set; }

	/// <summary>
	/// Gets or sets a value indicating whether <see cref="Dispose"/> has been called, after which the
	/// instance cannot be restarted. Only read or set while holding <see cref="Lock"/>.
	/// </summary>
	private bool IsDisposed { get; set; }

	/// <summary>
	/// Waits for a task to finish and discards however it finished.
	/// </summary>
	/// <param name="task">The task to wait on.</param>
	/// <returns>A task that completes when <paramref name="task"/> has, and never faults.</returns>
	/// <remarks>
	/// Awaiting a faulted task rethrows its exception. A previous polling loop that faulted — which is
	/// what an exception from the user's <see cref="Action"/> leaves behind — is replaceable exactly
	/// like one that ended normally, so a restart observes the fault and moves on instead.
	/// The continuation only observes the outcome, so it runs synchronously: a task that has already
	/// finished is waited on without queuing work to the thread pool. That lets <see cref="Start(IntervalActionOptions)"/>,
	/// and a restart with nothing left to wait for, return without blocking on a pool thread, which
	/// would stall under thread-pool starvation and cannot happen at all on single-threaded WebAssembly.
	/// </remarks>
	private static Task WaitAndDiscardOutcomeAsync(Task task) =>
		task.ContinueWith(
			static finished => { _ = finished.Exception; },
			CancellationToken.None,
			TaskContinuationOptions.ExecuteSynchronously,
			TaskScheduler.Default);

	/// <summary>
	/// Initializes a new instance of the <see cref="IntervalAction"/> class.
	/// Don't use this constructor. Use <see cref="Start(IntervalActionOptions)"/> instead.
	/// </summary>
	private IntervalAction() { }

	/// <summary>
	/// Starts a new <see cref="IntervalAction"/> with the specified options.
	/// </summary>
	/// <param name="intervalActionOptions">The options for configuring the interval action.</param>
	/// <returns>A new instance of <see cref="IntervalAction"/>.</returns>
	/// <exception cref="ArgumentNullException">
	/// Thrown if <paramref name="intervalActionOptions"/> is null, or if its <see cref="IntervalActionOptions.Action"/>
	/// is null and no <see cref="IntervalActionOptions.AsyncAction"/> is given.
	/// </exception>
	/// <exception cref="ArgumentException">
	/// Thrown if both <see cref="IntervalActionOptions.Action"/> and <see cref="IntervalActionOptions.AsyncAction"/> are set.
	/// </exception>
	/// <exception cref="ArgumentOutOfRangeException">
	/// Thrown if <see cref="IntervalActionOptions.PollingInterval"/> is shorter than one millisecond, which
	/// includes zero, negative values and <see cref="Timeout.InfiniteTimeSpan"/>, or longer than
	/// <see cref="int.MaxValue"/> milliseconds (about 24.8 days), or if <see cref="IntervalActionOptions.IntervalType"/>
	/// is not a defined <see cref="IntervalType"/> value.
	/// </exception>
	public static IntervalAction Start(IntervalActionOptions intervalActionOptions)
	{
		Ensure.NotNull(intervalActionOptions);

		if (intervalActionOptions.AsyncAction is null)
		{
			// Action defaults to the NoAction sentinel rather than null, so an Action left unset would
			// otherwise pass a null check and poll a no-op forever.
			if (intervalActionOptions.Action is null || ReferenceEquals(intervalActionOptions.Action, IntervalActionOptions.NoAction))
			{
				throw new ArgumentNullException(
					$"{nameof(intervalActionOptions)}.{nameof(IntervalActionOptions.Action)}",
					$"Set {nameof(IntervalActionOptions.Action)} or {nameof(IntervalActionOptions.AsyncAction)}.");
			}
		}
		else if (intervalActionOptions.Action is not null && !ReferenceEquals(intervalActionOptions.Action, IntervalActionOptions.NoAction))
		{
			throw new ArgumentException(
				$"Set either {nameof(IntervalActionOptions.Action)} or {nameof(IntervalActionOptions.AsyncAction)}, not both.",
				nameof(intervalActionOptions));
		}

		// Rejected here rather than left to Task.Delay in the polling loop, which can only honor whole
		// milliseconds up to int.MaxValue on every target. A negative interval would fault the loop
		// after the first run, and an infinite one would leave Restart() and Stop() waiting on a delay
		// that never ends. Anything under a millisecond, zero included, truncates to Task.Delay(0),
		// which completes synchronously and spins a core. Anything over int.MaxValue milliseconds lets
		// the action run once and then faults the loop.
		if (intervalActionOptions.PollingInterval < MinimumPollingInterval
			|| intervalActionOptions.PollingInterval > MaximumPollingInterval)
		{
			throw new ArgumentOutOfRangeException(
				nameof(intervalActionOptions),
				intervalActionOptions.PollingInterval,
				$"{nameof(IntervalActionOptions.PollingInterval)} must be between {MinimumPollingInterval} and {MaximumPollingInterval}.");
		}

		// An undefined value, such as a stale number bound from configuration, would match neither
		// branch that records a run, so the action would run on every poll and ignore ActionInterval.
		if (intervalActionOptions.IntervalType is not (IntervalType.FromLastCompletion or IntervalType.FromLastStart))
		{
			throw new ArgumentOutOfRangeException(
				nameof(intervalActionOptions),
				intervalActionOptions.IntervalType,
				$"{nameof(IntervalActionOptions.IntervalType)} must be {nameof(IntervalType.FromLastCompletion)} or {nameof(IntervalType.FromLastStart)}.");
		}

		IntervalAction intervalAction = new()
		{
			PollingInterval = intervalActionOptions.PollingInterval,
			Action = intervalActionOptions.Action ?? IntervalActionOptions.NoAction,
			AsyncAction = intervalActionOptions.AsyncAction,
			ActionInterval = intervalActionOptions.ActionInterval,
			IntervalType = intervalActionOptions.IntervalType,
			OnException = intervalActionOptions.OnException,
			ContinueOnException = intervalActionOptions.ContinueOnException,
		};

		intervalAction.Restart();

		return intervalAction;
	}

	/// <summary>
	/// Changes how long the action waits between runs, without stopping it.
	/// </summary>
	/// <param name="actionInterval">
	/// The new interval, measured as <see cref="IntervalActionOptions.ActionInterval"/> is. A negative
	/// interval keeps the action from running, as it does when given to <see cref="Start"/>.
	/// </param>
	/// <remarks>
	/// The new interval applies from the next poll, and is measured from the last run, which is kept:
	/// a run that is already overdue under the new interval starts on the next poll, and one that is
	/// not waits out the rest of it. A run in progress is not interrupted. The interval also survives
	/// <see cref="Stop"/> and <see cref="Restart"/>, and changing it on a stopped or disposed instance
	/// is allowed but runs nothing.
	/// </remarks>
	public void ChangeInterval(TimeSpan actionInterval)
	{
		lock (Lock)
		{
			ActionInterval = actionInterval;
		}
	}

	/// <summary>
	/// Stops the polling of the action.
	/// </summary>
	/// <remarks>
	/// A restart that is still pending when this is called is cancelled rather than left to resume
	/// polling once it finishes. A restart requested after this call is unaffected.
	/// A run that was dispatched but has not begun by the time this is called is skipped. A run that
	/// had already begun is not waited for: use <see cref="StopAsync"/> to wait until it has finished.
	/// The asynchronous action's token is cancelled on the thread pool, so its cancellation callbacks,
	/// and any cleanup they resume, never run on the caller's thread or hold this call up. A callback
	/// that throws is reported by <see cref="RethrowExceptions"/> rather than thrown from here.
	/// </remarks>
	public void Stop() => StopCore(out _, out _, out _);

	/// <summary>
	/// Stops the polling of the action, then waits for the polling loop and any run of the action
	/// that is still in flight to finish.
	/// </summary>
	/// <returns>
	/// A task that completes once no run of the action is executing and none can start, until the
	/// next <see cref="Restart"/> or <see cref="RestartAsync"/>.
	/// </returns>
	/// <remarks>
	/// <para>
	/// Use this rather than <see cref="Stop"/> before disposing anything the action uses. A run that
	/// <see cref="Stop"/> skips never starts, and a run that had already started is awaited.
	/// </para>
	/// <para>
	/// The returned task does not fault when the action did. Call <see cref="RethrowExceptions"/>
	/// afterwards to observe a failure from the final run.
	/// </para>
	/// <para>
	/// Called from inside the action, this does not wait for the run it is called from, which cannot
	/// finish until this returns. It still stops polling, so no further run starts, and waits for the
	/// polling loop to exit. A later <see cref="StopAsync"/> from outside the action waits for that run
	/// as usual.
	/// </para>
	/// <para>
	/// A task that <see cref="IntervalActionOptions.Action"/> starts, such as one handed the shutdown
	/// with <see cref="Task.Run(Action)"/>, is not the run, and its call waits for the run as one from
	/// outside does. Work that <see cref="IntervalActionOptions.AsyncAction"/> starts cannot be told
	/// apart from the run's own flow, so it is treated as the run and does not wait for it. To hand
	/// the shutdown of an asynchronous action to a background task that waits for the run, start that
	/// task inside <see cref="ExecutionContext.SuppressFlow"/>.
	/// </para>
	/// </remarks>
	public async Task StopAsync()
	{
		// Read before the first await, which may resume on another thread
		Task? callingSynchronousRun = currentSynchronousRun;
		Task? callingRun = CurrentRun.Value;

		// Only the loop and run this stop ended are waited on. A restart requested afterwards publishes a
		// new loop, which polls until some later stop, so reading PollingTask again here could wait on
		// it forever (ktsu-dev/IntervalAction#91).
		StopCore(out Task pollingTask, out Task? actionTask, out Task cancelTask);

		await WaitAndDiscardOutcomeAsync(pollingTask).ConfigureAwait(false);

		// So a cancellation callback that threw has been recorded for RethrowExceptions by the time this
		// returns, even when the action ignores its token
		await cancelTask.ConfigureAwait(false);

		// Waiting on the run this is called from would wait on itself (ktsu-dev/IntervalAction#103)
		if (actionTask is not null && actionTask != callingRun && actionTask != callingSynchronousRun)
		{
			await WaitAndDiscardOutcomeAsync(actionTask).ConfigureAwait(false);
		}
	}

	/// <summary>
	/// Stops the action for good: polling ends, a run that has not begun is skipped, and the instance
	/// can no longer be restarted.
	/// </summary>
	/// <remarks>
	/// <para>
	/// Like <see cref="Stop"/>, this does not wait for a run that had already begun. Await
	/// <see cref="StopAsync"/> first if the action uses anything that is about to be disposed.
	/// </para>
	/// <para>
	/// Calling this more than once has no further effect. <see cref="Restart"/> and
	/// <see cref="RestartAsync"/> throw <see cref="ObjectDisposedException"/> afterwards.
	/// </para>
	/// </remarks>
	public void Dispose()
	{
		lock (Lock)
		{
			IsDisposed = true;
		}

		Stop();
	}

	/// <summary>
	/// Stops polling and cancels the running asynchronous action, if any.
	/// </summary>
	/// <param name="pollingTask">The polling loop the stop ended.</param>
	/// <param name="actionTask">
	/// The run the stopped loop had claimed, if any. It is the last one that loop can start, because
	/// <see cref="TryRun(long)"/> refuses to claim a run once the stop has happened.
	/// </param>
	/// <param name="cancelTask">
	/// Completes once the running asynchronous action's token has been cancelled, or once a cancel an
	/// earlier stop started has finished, and never faults.
	/// </param>
	/// <remarks>
	/// A restart pending at the time of the stop has either published its loop already, which is then
	/// the one captured here, or will see the new <see cref="StopGeneration"/> and publish nothing,
	/// because <see cref="RestartCoreAsync"/> checks the generation and publishes under the same lock.
	/// </remarks>
	private void StopCore(out Task pollingTask, out Task? actionTask, out Task cancelTask)
	{
		Task? cancelToStart = null;

		lock (Lock)
		{
			long restartCount = RestartCount;
			StopGeneration++;
			EndPolling();
			pollingTask = PollingTask;
			actionTask = ActionTask;

			if (ActionCancellation is { } actionCancellation && actionCancellation != CancellingSource)
			{
				cancelToStart = new Task(() => CancelAction(actionCancellation, restartCount), CancellationToken.None);
				ActionCancellationTask = cancelToStart;
				CancellingSource = actionCancellation;
			}

			// Otherwise an earlier stop is already cancelling the running action's token, or cancelled
			// the last run's, and its callbacks may still be running. Cancelling again would return at
			// once without waiting for them (ktsu-dev/IntervalAction#122).
			cancelTask = ActionCancellationTask ?? Task.CompletedTask;
		}

		// Cancelling runs the token's callbacks, and whatever continuations they complete, on the
		// cancelling thread. With an action that waits through ct.Register, that is the action's own
		// cleanup, so cancelling here would hold the caller of Stop() for as long as the cleanup took,
		// or deadlock a UI thread the cleanup marshals back to (ktsu-dev/IntervalAction#83). The cancel
		// is handed to the thread pool instead, outside the lock for the same reason.
		cancelToStart?.Start(TaskScheduler.Default);
	}

	/// <summary>
	/// Cancels a run's token on behalf of <see cref="StopCore"/>, recording a callback that throws so
	/// <see cref="RethrowExceptions"/> reports it.
	/// </summary>
	/// <param name="actionCancellation">The source handed to the run.</param>
	/// <param name="restartCount">
	/// The value of <see cref="RestartCount"/> when the stop happened. A failure is dropped once a
	/// restart has happened since, as the restart would have discarded it had it been recorded in time.
	/// </param>
	private void CancelAction(CancellationTokenSource actionCancellation, long restartCount)
	{
		try
		{
			actionCancellation.Cancel();
		}
		catch (ObjectDisposedException)
		{
			// The run finished and disposed its source before the cancel got to it: nothing to cancel
		}
		catch (AggregateException exception)
		{
			lock (Lock)
			{
				if (RestartCount == restartCount)
				{
					CancellationFailure = exception.InnerExceptions.Count == 1 ? exception.InnerException : exception;
				}
			}
		}
	}

	/// <summary>
	/// Tells the running polling loop to exit, cutting short the delay it is waiting in.
	/// Callers hold <see cref="Lock"/>.
	/// </summary>
	/// <remarks>
	/// Cancelling is synchronous on purpose: <c>CancelAsync</c> cannot be awaited under a lock and is
	/// not available on netstandard. The only registration on the token is the loop's delay, so the
	/// cancel does no more than complete that delay.
	/// </remarks>
	private void EndPolling()
	{
		ShouldPoll = false;
		PollingCancellation?.Cancel();
	}

	/// <summary>
	/// Restarts the polling of the action.
	/// </summary>
	/// <exception cref="ObjectDisposedException">Thrown if the instance has been disposed.</exception>
	public void Restart() => RestartAsync().Wait(CancellationToken.None);

	/// <summary>
	/// Asynchronously restarts the polling of the action.
	/// </summary>
	/// <returns>A task that represents the asynchronous operation.</returns>
	/// <exception cref="ObjectDisposedException">Thrown if the instance has been disposed.</exception>
	public Task RestartAsync()
	{
		lock (Lock)
		{
			ObjectDisposedException.ThrowIf(IsDisposed, this);

			return RestartGate = RestartCoreAsync(RestartGate, StopGeneration);
		}
	}

	/// <summary>
	/// Stops any current polling and starts a fresh polling task, once <paramref name="previousRestart"/> has finished.
	/// </summary>
	/// <param name="previousRestart">The restart this one follows, so that restarts do not interleave.</param>
	/// <param name="stopGeneration">
	/// The value of <see cref="StopGeneration"/> when the restart was requested. If a
	/// <see cref="Stop"/> has happened since, the restart ends without starting a new loop.
	/// </param>
	/// <returns>A task that represents the asynchronous operation.</returns>
	private async Task RestartCoreAsync(Task previousRestart, long stopGeneration)
	{
		await WaitAndDiscardOutcomeAsync(previousRestart).ConfigureAwait(false);

		// Wait for the old loop whether or not it is still meant to be polling. After Stop() it can
		// still be inside its delay, and would see ShouldPoll set again below and keep running
		// alongside the new loop, unreferenced. This ends polling directly rather than calling
		// Stop(), which would count as a caller's stop and cancel this very restart.
		lock (Lock)
		{
			EndPolling();
		}

		await WaitAndDiscardOutcomeAsync(PollingTask).ConfigureAwait(false);

		lock (Lock)
		{
			if (StopGeneration != stopGeneration)
			{
				return;
			}

			CancellationTokenSource cancellation = new();
			ShouldPoll = true;
			PollingCancellation = cancellation;

			// A faulted action task is left in place by TryRun, which throws rather than clearing it.
			// The new loop's first tick would observe it again and fault too, so the restart would
			// have replaced one dead loop with another. Only a task that has finished is cleared: an
			// action still running keeps its slot, which is what stops the new loop overlapping it.
			if (ActionTask?.IsCompleted ?? false)
			{
				_ = ActionTask.Exception;
				ActionTask = null;
			}

			CancellationFailure = null;
			RestartCount++;

			// Published under the same lock as the generation check, so a stop either sees this loop as
			// PollingTask or makes this restart publish nothing
			PollingTask = Task.Run(() => PollAsync(cancellation, stopGeneration), CancellationToken.None);
		}
	}

	/// <summary>
	/// The polling loop a restart starts: runs the action when it is due, then waits out the polling
	/// interval, until polling is ended.
	/// </summary>
	/// <param name="cancellation">Cuts the polling delay short when polling is ended. Disposed on exit.</param>
	/// <param name="stopGeneration">The value of <see cref="StopGeneration"/> the loop was started under.</param>
	/// <returns>A task that completes when the loop exits.</returns>
	private async Task PollAsync(CancellationTokenSource cancellation, long stopGeneration)
	{
		try
		{
			bool shouldPoll;

			lock (Lock)
			{
				shouldPoll = ShouldPoll;
			}

			while (shouldPoll)
			{
				// Passing the generation this loop was started under lets TryRun refuse to claim a run
				// if Stop() lands between the ShouldPoll read above and the claim
				TryRun(stopGeneration);

				try
				{
					await WaitOutPollingIntervalAsync(cancellation.Token).ConfigureAwait(false);
				}
				catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
				{
					// Stopped or restarted mid-delay: a normal exit, not a fault
					break;
				}

				lock (Lock)
				{
					shouldPoll = ShouldPoll;
				}
			}
		}
		finally
		{
			lock (Lock)
			{
				if (PollingCancellation == cancellation)
				{
					PollingCancellation = null;
				}
			}

			cancellation.Dispose();
		}
	}

	/// <summary>
	/// Waits at least <see cref="PollingInterval"/>, as measured on a monotonic clock, and in
	/// FromLastCompletion mode at least until the run that finishes meanwhile is due, bounded by
	/// <see cref="PollingInterval"/> past its completion.
	/// </summary>
	/// <param name="cancellationToken">Ends the wait early.</param>
	/// <returns>A task that completes once the whole polling interval has passed.</returns>
	/// <remarks>
	/// <para>
	/// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> counts whole system timer ticks, so it can
	/// wake up to one tick early. With the action interval a multiple of the polling interval, that
	/// early tick lands just short of the run being due, and the run slips a whole polling interval.
	/// Topping the wait up to the full interval keeps the tick from arriving before the run is due.
	/// </para>
	/// <para>
	/// A FromLastCompletion run is stamped when it finishes, but the wait starts as soon as the run is
	/// dispatched. Measured from the dispatch, the next tick came out short of the run being due by
	/// however long the run took, so with equal polling and action intervals every run slipped a whole
	/// polling interval and the action ran at half the requested rate. The wait therefore also lasts
	/// until the smaller of <see cref="ActionInterval"/> and <see cref="PollingInterval"/> has passed
	/// since a run that finishes while it is in progress.
	/// </para>
	/// <para>
	/// The extension stops at the run being due rather than always lasting a full polling interval.
	/// When <see cref="ActionInterval"/> plus the run time fits inside one polling interval, the next
	/// run is already due on the next tick, so the wait keeps to the polling grid instead of slipping
	/// by the run time every cycle.
	/// </para>
	/// </remarks>
	private async Task WaitOutPollingIntervalAsync(CancellationToken cancellationToken)
	{
		long start = Stopwatch.GetTimestamp();
		TimeSpan remaining = PollingInterval;

		while (remaining > TimeSpan.Zero)
		{
			await Task.Delay(TimeSpan.FromMilliseconds(Math.Ceiling(remaining.TotalMilliseconds)), cancellationToken).ConfigureAwait(false);

			long now = Stopwatch.GetTimestamp();
			remaining = PollingInterval - GetElapsedTime(start, now);

			lock (Lock)
			{
				if (LastCompletionTimestamp is long completedAt && completedAt > start)
				{
					TimeSpan untilDue = (ActionInterval < PollingInterval ? ActionInterval : PollingInterval) - GetElapsedTime(completedAt, now);
					if (untilDue > remaining)
					{
						remaining = untilDue;
					}
				}
			}
		}
	}

	/// <summary>
	/// Attempts to run the action if the specified interval has passed since the last execution.
	/// </summary>
	/// <returns><c>true</c> if the action was started; otherwise, <c>false</c>.</returns>
	internal bool TryRun()
	{
		long stopGeneration;

		lock (Lock)
		{
			stopGeneration = StopGeneration;
		}

		return TryRun(stopGeneration);
	}

	/// <summary>
	/// Attempts to run the action if the specified interval has passed since the last execution, and
	/// no <see cref="Stop"/> has happened since <paramref name="stopGeneration"/> was read.
	/// </summary>
	/// <param name="stopGeneration">
	/// The value of <see cref="StopGeneration"/> the caller is running under. The run is neither
	/// claimed, nor, once claimed, begun, if a <see cref="Stop"/> has happened since.
	/// </param>
	/// <returns><c>true</c> if the action was dispatched; otherwise, <c>false</c>.</returns>
	private bool TryRun(long stopGeneration)
	{
		Ensure.NotNull(Action);

		// Check and claim ActionTask under the lock, so two callers can never both see it empty and
		// each start the action
		lock (Lock)
		{
			if (ActionTask?.IsCompleted ?? false)
			{
				// With ContinueOnException the failure was reported to OnException as the run failed, so
				// it is only observed here, and the slot is cleared like a successful run's
				if (GetActionFailure(ActionTask) is { } failure && !ContinueOnException)
				{
					// Rethrow through ExceptionDispatchInfo so the trace still shows where the action failed
					Rethrow(failure);
				}

				ActionTask = null;
			}

			if (StopGeneration != stopGeneration)
			{
				return false;
			}

			// Read once, so the moment the run is judged due is also the moment a FromLastStart run is
			// recorded as starting
			long now = GetTimestamp();

			if (ActionInterval >= TimeSpan.Zero && ActionTask is null && HasIntervalElapsed(now))
			{
				if (AsyncAction is { } asyncAction)
				{
					CancellationTokenSource cancellation = new();
					ActionCancellation = cancellation;
					ActionTask = Task.Run(() => RunAsyncAction(asyncAction, cancellation, stopGeneration, now), CancellationToken.None);
					return true;
				}

				ActionTask = Task.Run(() =>
				{
					if (!TryBeginRun(stopGeneration, now, out Task? run))
					{
						return;
					}

					Task? enclosingRun = SetCurrentSynchronousRun(run);
					try
					{
						Action();
					}
					catch (Exception exception)
					{
						ReportFailure(exception);
						throw;
					}
					finally
					{
						SetCurrentSynchronousRun(enclosingRun);

						// A failed run still counts, as it does for FromLastStart, so a restart after
						// a fault waits out the interval instead of running the action again at once
						if (IntervalType == IntervalType.FromLastCompletion)
						{
							RecordRun();
						}
					}
				}, CancellationToken.None);

				return true;
			}

			return false;
		}
	}

	/// <summary>
	/// Decides, once a dispatched run is finally executing, whether it may still call the action.
	/// </summary>
	/// <param name="stopGeneration">The value of <see cref="StopGeneration"/> the run was claimed under.</param>
	/// <param name="claimedAt">The <see cref="GetTimestamp"/> reading the run was judged due at.</param>
	/// <param name="run">This run's <see cref="ActionTask"/>, read under <see cref="Lock"/>.</param>
	/// <returns><see langword="false"/> if <see cref="Stop"/> has been called since the run was claimed.</returns>
	/// <remarks>
	/// <para>
	/// The run is claimed under <see cref="Lock"/>, but the thread pool starts it later. Without this
	/// check, a <see cref="Stop"/> in between would return, the polling loop would exit, and the action
	/// would still begin afterwards, possibly against resources the caller had already disposed.
	/// </para>
	/// <para>
	/// A FromLastStart run is recorded as starting at <paramref name="claimedAt"/>, not when the thread
	/// pool got to it. Stamping the later moment shortened the next tick's measurement by that dispatch
	/// delay, so with the action interval a multiple of the polling interval the next run regularly
	/// came out just short of due and slipped a whole polling interval.
	/// </para>
	/// </remarks>
	private bool TryBeginRun(long stopGeneration, long claimedAt, out Task? run)
	{
		lock (Lock)
		{
			run = null;
			if (StopGeneration != stopGeneration)
			{
				return false;
			}

			// Recorded under the same lock as the check, rather than through RecordRun, so a run that
			// begins is always one that a stop had not yet reached
			if (IntervalType == IntervalType.FromLastStart)
			{
				LastRunTime = DateTimeOffset.Now;
				LastRunTimestamp = claimedAt;
			}

			// TryRun assigns ActionTask under this lock before the run can take it, and does not replace
			// it until the run completes, so it is this run's task
			run = ActionTask;

			return true;
		}
	}

	/// <summary>
	/// Runs <see cref="AsyncAction"/> once, so that the returned task completes when its work does.
	/// </summary>
	/// <param name="asyncAction">The action to run.</param>
	/// <param name="cancellation">The source whose token the action receives, and which this run disposes.</param>
	/// <param name="stopGeneration">The value of <see cref="StopGeneration"/> the run was claimed under.</param>
	/// <param name="claimedAt">The <see cref="GetTimestamp"/> reading the run was judged due at.</param>
	/// <returns>A task that completes, or faults, when the action does.</returns>
	private async Task RunAsyncAction(Func<CancellationToken, Task> asyncAction, CancellationTokenSource cancellation, long stopGeneration, long claimedAt)
	{
		try
		{
			if (!TryBeginRun(stopGeneration, claimedAt, out Task? run))
			{
				return;
			}

			// Set on this method's flow, so it reaches the action and is undone when this run returns
			CurrentRun.Value = run;

			try
			{
				await asyncAction(cancellation.Token).ConfigureAwait(false);
			}
			catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
			{
				// Stop() asked the action to give up, and it did: that is how a run ends after a stop,
				// not a failure to report
			}
			catch (Exception exception)
			{
				ReportFailure(exception);
				throw;
			}
			finally
			{
				// A failed run still counts, as it does for FromLastStart, so a restart after a fault
				// waits out the interval instead of running the action again at once
				if (IntervalType == IntervalType.FromLastCompletion)
				{
					RecordRun();
				}
			}
		}
		finally
		{
			lock (Lock)
			{
				if (ActionCancellation == cancellation)
				{
					ActionCancellation = null;
					CancellingSource = null;
				}
			}

			cancellation.Dispose();
		}
	}

	/// <summary>
	/// Hands the exception a run failed with to <see cref="OnException"/>, if one was given.
	/// </summary>
	/// <param name="exception">The exception the action threw.</param>
	/// <remarks>
	/// Called from the run itself, outside <see cref="Lock"/>, so the callback may call
	/// <see cref="Stop"/> or <see cref="Restart"/> without deadlocking.
	/// </remarks>
	private void ReportFailure(Exception exception) => OnException?.Invoke(exception);

	/// <summary>
	/// Returns the exception a finished action run failed with, or <see langword="null"/> if it succeeded.
	/// </summary>
	/// <param name="actionTask">A completed <see cref="ActionTask"/>.</param>
	/// <returns>The exception the action threw, or <see langword="null"/>.</returns>
	/// <remarks>
	/// An action that throws an <see cref="OperationCanceledException"/>, such as the
	/// <see cref="TaskCanceledException"/> HttpClient reports a timeout with, leaves an asynchronous
	/// run Canceled rather than Faulted, with no <see cref="Task.Exception"/>. Nothing cancels a run on
	/// purpose: a run that <see cref="Stop"/> cancels ends normally. So a Canceled run is a failure,
	/// and awaiting it recovers the exception the action threw.
	/// </remarks>
	private static Exception? GetActionFailure(Task actionTask)
	{
		if (actionTask.IsFaulted)
		{
			return actionTask.Exception?.GetBaseException();
		}

		if (actionTask.IsCanceled)
		{
			try
			{
				actionTask.GetAwaiter().GetResult();
			}
			catch (OperationCanceledException exception)
			{
				return exception;
			}
		}

		return null;
	}

	/// <summary>
	/// Reports whether <see cref="ActionInterval"/> has passed since the last run, measured on a
	/// monotonic clock. Callers hold <see cref="Lock"/>.
	/// </summary>
	/// <param name="now">The current <see cref="GetTimestamp"/> reading.</param>
	/// <remarks>
	/// A run is due once exactly the interval has passed. A strict comparison would turn a tick that
	/// lands right on the interval into a wait for the next one.
	/// </remarks>
	private bool HasIntervalElapsed(long now) =>
		LastRunTimestamp is not long lastRun || GetElapsedTime(lastRun, now) >= ActionInterval;

	/// <summary>
	/// Records that the action has just run.
	/// </summary>
	private void RecordRun()
	{
		lock (Lock)
		{
			LastRunTime = DateTimeOffset.Now;
			LastRunTimestamp = GetTimestamp();
			LastCompletionTimestamp = Stopwatch.GetTimestamp();
		}
	}

	/// <summary>
	/// Returns the time elapsed between two <see cref="Stopwatch"/> timestamps.
	/// </summary>
	/// <param name="startingTimestamp">The earlier timestamp.</param>
	/// <param name="endingTimestamp">The later timestamp.</param>
	/// <returns>The time elapsed from <paramref name="startingTimestamp"/> to <paramref name="endingTimestamp"/>.</returns>
	/// <remarks>Stopwatch.GetElapsedTime does this, but only from .NET 7.</remarks>
	private static TimeSpan GetElapsedTime(long startingTimestamp, long endingTimestamp) =>
		TimeSpan.FromTicks((long)((endingTimestamp - startingTimestamp) * ((double)TimeSpan.TicksPerSecond / Stopwatch.Frequency)));

	/// <summary>
	/// Rethrows any exceptions that occurred during the polling task.
	/// </summary>
	/// <remarks>
	/// An action's exception normally reaches <see cref="PollingTask"/> on the tick after the action
	/// faults. After <see cref="Stop"/> there is no later tick, so an action that was still running
	/// when polling stopped, and then threw, would leave its exception on <see cref="ActionTask"/>
	/// where nothing reads it. That is checked here too, so the usual shutdown sequence of
	/// <see cref="Stop"/> then <see cref="RethrowExceptions"/> reports a failure from the final run.
	/// Failing that, it reports an exception a callback on the asynchronous action's token threw when
	/// a stop cancelled it.
	/// A restart still discards such an exception, as it does a faulted polling loop.
	/// With <see cref="IntervalActionOptions.ContinueOnException"/> set, a failed run is handled by
	/// polling on, and reported only through <see cref="IntervalActionOptions.OnException"/>, so it is
	/// not rethrown here.
	/// </remarks>
	public void RethrowExceptions()
	{
		Exception? exception = PollingTask.Exception?.GetBaseException();

		if (exception is null)
		{
			lock (Lock)
			{
				exception = !ContinueOnException && ActionTask is { IsCompleted: true } finishedAction
					? GetActionFailure(finishedAction)
					: null;

				exception ??= CancellationFailure;
			}
		}

		if (exception is not null)
		{
			Rethrow(exception);
		}
	}

	/// <summary>
	/// Rethrows a failure with the trace from where the action threw, through one
	/// <see cref="ExceptionDispatchInfo"/> per failure, so repeated rethrows don't grow the trace.
	/// </summary>
	/// <param name="failure">The exception to rethrow.</param>
	private void Rethrow(Exception failure)
	{
		ExceptionDispatchInfo captured;
		lock (Lock)
		{
			if (RethrownFailure is not { } previous || !ReferenceEquals(previous.SourceException, failure))
			{
				RethrownFailure = ExceptionDispatchInfo.Capture(failure);
			}

			captured = RethrownFailure;
		}

		captured.Throw();
	}
}
