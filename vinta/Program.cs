using System.CommandLine;
using Vinta;
using Vinta.Commands;

var root = new RootCommand("Move Salesforce data through a local SQL workspace")
{
    PullCommand.Create(),
    PushCommand.Create(),
};

// The first Ctrl-C stops the command cleanly; a second one ends vinta at once.
using var stop = new CancellationTokenSource();

Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = !stop.IsCancellationRequested;
    stop.Cancel();
};

// Errors the user can act on get a plain message.
// Anything else is a bug and keeps its stack trace.
var configuration = new InvocationConfiguration
{
    EnableDefaultExceptionHandler = false,
    ProcessTerminationTimeout = null,
};

try
{
    return await root.Parse(args).InvokeAsync(configuration, stop.Token);
}
catch (VintaException e)
{
    Console.Error.WriteLine($"vinta: {e.Message}");
    return 1;
}
catch (OperationCanceledException) when (stop.IsCancellationRequested)
{
    Console.Error.WriteLine("vinta: stopped");
    return 130;
}
