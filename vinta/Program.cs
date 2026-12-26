using System.CommandLine;
using Vinta.Commands;

var root = new RootCommand("Move Salesforce data through a local SQL workspace")
{
    PullCommand.Create(),
    PushCommand.Create(),
};

return root.Parse(args).Invoke();
