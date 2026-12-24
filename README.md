# ktsu.IntervalAction

> A .NET library that provides a simple way to execute an action at a specified interval.

[![License](https://img.shields.io/github/license/ktsu-dev/IntervalAction.svg?label=License&logo=nuget)](LICENSE.md)
[![NuGet Version](https://img.shields.io/nuget/v/ktsu.IntervalAction?label=Stable&logo=nuget)](https://nuget.org/packages/ktsu.IntervalAction)
[![NuGet Version](https://img.shields.io/nuget/vpre/ktsu.IntervalAction?label=Latest&logo=nuget)](https://nuget.org/packages/ktsu.IntervalAction)
[![NuGet Downloads](https://img.shields.io/nuget/dt/ktsu.IntervalAction?label=Downloads&logo=nuget)](https://nuget.org/packages/ktsu.IntervalAction)
[![GitHub commit activity](https://img.shields.io/github/commit-activity/m/ktsu-dev/IntervalAction?label=Commits&logo=github)](https://github.com/ktsu-dev/IntervalAction/commits/main)
[![GitHub contributors](https://img.shields.io/github/contributors/ktsu-dev/IntervalAction?label=Contributors&logo=github)](https://github.com/ktsu-dev/IntervalAction/graphs/contributors)
[![GitHub Actions Workflow Status](https://img.shields.io/github/actions/workflow/status/ktsu-dev/IntervalAction/dotnet.yml?branch=main&label=Build&logo=github)](https://github.com/ktsu-dev/IntervalAction/actions)

## Introduction

IntervalAction is a .NET library that provides a simple and flexible way to execute an action at a specified interval. It offers precise control over execution timing, various interval types, and easy management of scheduled actions. Designed for scenarios where you need recurring tasks like polling, background processing, or timed updates.

## Features

- **Flexible Timing**: Execute actions at precise intervals
- **Interval Types**: Choose between running intervals from last start or last completion
- **Configurable Polling**: Fine-tune polling frequency for better performance
- **Immediate Execution**: Option to execute actions immediately on start
- **Start/Stop Control**: Easily pause and restart scheduled actions
- **Thread Safety**: Safe for concurrent access from multiple threads
- **Low Overhead**: Minimal resource usage during idle periods
- **Supports .NET 8.0 and .NET 9.0**: Modern .NET support

## Installation

### Package Manager Console

```powershell
Install-Package ktsu.IntervalAction
```

### .NET CLI

```bash
dotnet add package ktsu.IntervalAction
```

### Package Reference

```xml
<PackageReference Include="ktsu.IntervalAction" Version="x.y.z" />
```

## Usage Examples

### Basic Example

```csharp
using ktsu.IntervalAction;

var intervalAction = IntervalAction.Start(new()
{
    Action = () => Console.WriteLine("Hello, World!"),
    ActionInterval = TimeSpan.FromSeconds(1),
    PollingInterval = TimeSpan.FromMilliseconds(100), // Optional, default is 1 second
    IntervalType = IntervalType.FromLastStart // Optional, default is FromLastCompletion
});

// An action will execute immediately and then every second
// outputting "Hello, World!" to the console until stopped

intervalAction.Stop();

// The action will no longer execute until you call Restart()

intervalAction.Restart();
```

### Using FromLastCompletion Interval Type

```csharp
using ktsu.IntervalAction;

var intervalAction = IntervalAction.Start(new()
{
    Action = () =>
    {
        Console.WriteLine($"Action started at: {DateTimeOffset.Now}");
        // Simulate a task that takes some time to complete
        Task.Delay(500).Wait();
        Console.WriteLine($"Action completed at: {DateTimeOffset.Now}");
    },
    ActionInterval = TimeSpan.FromSeconds(2),
    PollingInterval = TimeSpan.FromMilliseconds(100),
    IntervalType = IntervalType.FromLastCompletion // Waits until the action completes before starting the interval timer
});

// The action will execute immediately and then every 2 seconds after the previous execution completes
```

### Handling Long-Running Tasks

```csharp
using ktsu.IntervalAction;

var intervalAction = IntervalAction.Start(new()
{
    // AsyncAction, not Action: an async lambda assigned to Action becomes async void, which
    // returns at its first await, so runs would overlap and exceptions would crash the process
    AsyncAction = async cancellationToken =>
    {
        Console.WriteLine("Starting long-running task...");
        
        // Simulate a long-running task; the token is cancelled by Stop()
        await Task.Delay(5000, cancellationToken);
        
        Console.WriteLine("Long-running task completed");
    },
    ActionInterval = TimeSpan.FromSeconds(10),
    IntervalType = IntervalType.FromLastCompletion // Important for long-running tasks
});

// For cleanup when done
await Task.Delay(60000); // Run for 1 minute

// StopAsync cancels the token, then waits for the run in progress to finish, so nothing the
// action uses is disposed while it is still running. Stop() returns without waiting.
await intervalAction.StopAsync();
intervalAction.RethrowExceptions(); // Reports a failure from the final run, if there was one
```

### Handling Failures

By default, an exception from the action ends polling: the action does not run again until
`Restart()`, and `RethrowExceptions()` reports the failure. For a background poller that should
survive a transient failure, set `ContinueOnException` and report failures through `OnException`:

```csharp
using ktsu.IntervalAction;

var intervalAction = IntervalAction.Start(new()
{
    AsyncAction = async cancellationToken => await RefreshCacheAsync(cancellationToken),
    ActionInterval = TimeSpan.FromMinutes(5),
    // Called once per failed run, on the thread the run failed on
    OnException = exception => logger.LogWarning(exception, "Cache refresh failed"),
    // The failed run counts toward the interval, and the action runs again when it is next due
    ContinueOnException = true,
});
```

### Dynamic Interval Adjustment

```csharp
using ktsu.IntervalAction;

// Create with initial settings
var options = new IntervalActionOptions
{
    Action = () => Console.WriteLine($"Tick at {DateTime.Now}"),
    ActionInterval = TimeSpan.FromSeconds(5)
};

var intervalAction = IntervalAction.Start(options);

// Later, adjust the interval
await Task.Delay(20000); // After 20 seconds

// Takes effect from the next poll, measured from the last run. The action keeps running.
intervalAction.ChangeInterval(TimeSpan.FromSeconds(1));

Console.WriteLine("Interval changed to 1 second");
```

## API Reference

### `IntervalAction` Class

The main class for scheduling recurring actions.

It implements `IDisposable`.

#### Methods

| Name | Parameters | Return Type | Description |
|------|------------|-------------|-------------|
| `Start` | `IntervalActionOptions options` | `IntervalAction` | Static factory method to create and start an interval action |
| `Stop` | | `void` | Stops the scheduled action from running; a run already in progress is not waited for. An async action's token is cancelled on the thread pool, so its cancellation cleanup never runs on, or blocks, the caller's thread |
| `StopAsync` | | `Task` | Stops the scheduled action, then completes once the polling loop has exited and any run in progress has finished. Use it before disposing anything the action uses. Called from inside the action, it does not wait for the run it is called from, so the action can stop its own polling. A task a synchronous `Action` starts waits for the run as usual; one an `AsyncAction` starts is treated as the run unless it was started inside `ExecutionContext.SuppressFlow()` |
| `Restart` | | `void` | Restarts a previously stopped action |
| `RestartAsync` | | `Task` | Restarts a previously stopped action, completing once the new polling loop has started |
| `ChangeInterval` | `TimeSpan actionInterval` | `void` | Changes the interval of a running action. It applies from the next poll and is measured from the last run, and a run in progress is not interrupted |
| `RethrowExceptions` | | `void` | Rethrows the exception the action last failed with, if any. By default a failed run ends polling until `Restart`; with `ContinueOnException` set, failures are reported only through `OnException` and are not rethrown here |
| `Dispose` | | `void` | Stops the action for good, like `Stop`, after which `Restart` throws `ObjectDisposedException`. An instance that is never stopped or disposed keeps running even when nothing references it |

### `IntervalActionOptions` Class

Configuration options for an interval action.

#### Properties

| Name | Type | Description |
|------|------|-------------|
| `Action` | `Action` | The action to execute at intervals (set this or `AsyncAction`) |
| `AsyncAction` | `Func<CancellationToken, Task>` | An asynchronous action to execute at intervals; a run lasts until its task completes, and the token is cancelled by `Stop()` (set this or `Action`) |
| `ActionInterval` | `TimeSpan` | The interval between executions (required) |
| `PollingInterval` | `TimeSpan` | How frequently to check if action should run (optional, default 1 second; must be between 1 ms and `int.MaxValue` ms, about 24.8 days) |
| `IntervalType` | `IntervalType` | Determines how intervals are measured (optional, default FromLastCompletion) |
| `OnException` | `Action<Exception>` | Called with the exception of each failed run, on the thread the run failed on (optional). A cancellation that `Stop()` requested is not a failure |
| `ContinueOnException` | `bool` | Whether polling goes on after a failed run (optional, default `false`, which ends polling until `Restart`) |

### `IntervalType` Enum

Defines how the interval is measured.

| Value | Description |
|-------|-------------|
| `FromLastCompletion` | The interval starts after the action has completed |
| `FromLastStart` | The interval starts when the action begins executing |

## Contributing

Contributions are welcome! Here's how you can help:

1. Fork the repository
2. Create your feature branch (`git checkout -b feature/amazing-feature`)
3. Commit your changes (`git commit -m 'Add some amazing feature'`)
4. Push to the branch (`git push origin feature/amazing-feature`)
5. Open a Pull Request

Please make sure to update tests as appropriate and adhere to the existing coding style.

## License

This project is licensed under the MIT License - see the [LICENSE.md](LICENSE.md) file for details.

## Versioning

Check the [CHANGELOG.md](CHANGELOG.md) for detailed release notes and version changes.

## Acknowledgements

Special thanks to all contributors and the .NET community for their support.
