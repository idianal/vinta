using System.CommandLine;
using Vinta;
using Vinta.Commands;

var root = new RootCommand("Move Salesforce data through a local SQL workspace")
{
    PullCommand.Create(),
    PushCommand.Create(),
};

// Errors the user can act on get a plain message.
// Anything else is a bug and keeps its stack trace.
var configuration = new InvocationConfiguration { EnableDefaultExceptionHandler = false };

try
{
    return root.Parse(args).Invoke(configuration);
}
catch (VintaException e)
{
    Console.Error.WriteLine($"vinta: {e.Message}");
    return 1;
}
