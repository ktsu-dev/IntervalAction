// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.IntervalAction;

/// <summary>
/// Specifies the type of interval for the <see cref="IntervalAction"/>.
/// </summary>
public enum IntervalType
{
	/// <summary>
	/// The interval is measured from the last completion time of the action.
	/// </summary>
	FromLastCompletion,

	/// <summary>
	/// The interval is measured from the last start time of the action.
	/// </summary>
	FromLastStart,
}

/// <summary>
/// Options for configuring an <see cref="IntervalAction"/>.
/// </summary>
public class IntervalActionOptions
{
	/// <summary>
	/// The polling interval for checking the action's status and attempting to start the action.
	/// Default is 1 second. Decreasing this value will increase the frequency of checks and the responsiveness of the action at the cost of performance.
	/// </summary>
	public TimeSpan PollingInterval { get; init; } = TimeSpan.FromSeconds(1);

	/// <summary>
	/// The interval at which the action should be executed.
	/// </summary>
	public TimeSpan ActionInterval { get; init; } = TimeSpan.Zero;

	/// <summary>
	/// The default <see cref="Action"/>, which does nothing. Kept as one instance so that
	/// <see cref="IntervalAction.Start(IntervalActionOptions)"/> can tell an <see cref="Action"/>
	/// that was left alone from one that was set alongside <see cref="AsyncAction"/>.
	/// </summary>
	internal static Action NoAction { get; } = () => { };

	/// <summary>
	/// The action to be executed at each interval.
	/// </summary>
	/// <remarks>
	/// Do not assign an async lambda to this property: it compiles to <c>async void</c>, which returns
	/// at its first <see langword="await"/>. The run then looks finished while its work continues,
	/// so runs overlap, <see cref="IntervalType.FromLastCompletion"/> measures from the first await,
	/// and an exception after the await crashes the process. Use <see cref="AsyncAction"/> instead.
	/// </remarks>
	public Action Action { get; init; } = NoAction;

	/// <summary>
	/// The asynchronous action to be executed at each interval, in place of <see cref="Action"/>.
	/// </summary>
	/// <remarks>
	/// A run lasts until the returned task completes, so runs never overlap,
	/// <see cref="IntervalType.FromLastCompletion"/> measures from when the work actually finished, and
	/// an exception thrown after an <see langword="await"/> is reported by
	/// <see cref="IntervalAction.RethrowExceptions"/> like one from a synchronous action. The token is
	/// cancelled when <see cref="IntervalAction.Stop"/> is called; a run that ends by throwing
	/// <see cref="OperationCanceledException"/> because of it is treated as a normal completion.
	/// Set either this or <see cref="Action"/>, not both.
	/// </remarks>
	public Func<CancellationToken, Task>? AsyncAction { get; init; }

	/// <summary>
	/// Called with the exception a run of the action failed with, once per failed run, on the thread
	/// the run failed on and before the polling loop sees the failure.
	/// </summary>
	/// <remarks>
	/// A run of <see cref="AsyncAction"/> that ends with <see cref="OperationCanceledException"/>
	/// because <see cref="IntervalAction.Stop"/> cancelled its token has not failed, and is not
	/// reported. The callback should not throw: an exception it throws becomes the run's failure in
	/// place of the action's. Setting this does not change what happens after a failure; see
	/// <see cref="ContinueOnException"/>.
	/// </remarks>
	public Action<Exception>? OnException { get; init; }

	/// <summary>
	/// Whether polling goes on after a run of the action fails. Default is <see langword="false"/>.
	/// </summary>
	/// <remarks>
	/// <para>
	/// By default, the polling tick after a failed run rethrows its exception and polling ends, so the
	/// action does not run again until <see cref="IntervalAction.Restart"/>, and
	/// <see cref="IntervalAction.RethrowExceptions"/> reports the failure.
	/// </para>
	/// <para>
	/// When <see langword="true"/>, a failed run counts toward <see cref="ActionInterval"/> like any
	/// other, and the action runs again when it is next due. The failure is then considered handled:
	/// report it through <see cref="OnException"/>, because
	/// <see cref="IntervalAction.RethrowExceptions"/> does not.
	/// </para>
	/// </remarks>
	public bool ContinueOnException { get; init; }

	/// <summary>
	/// The type of interval measurement for the action, either from the last completion or start time of the action.
	/// Default is <see cref="IntervalType.FromLastCompletion"/>.
	///
	/// NOTE: Tasks will not be started if the previous task is still running to prevent overlapping executions.
	/// If the task is still running when the interval is reached, the new task will be started on the next polling interval after the previous task completes.
	/// </summary>
	public IntervalType IntervalType { get; init; }
}
