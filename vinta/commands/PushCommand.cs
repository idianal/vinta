using System.CommandLine;

namespace Vinta.Commands;

/// <summary>vinta push: sends the rows of a load table to Salesforce.</summary>
internal static class PushCommand
{
    public static Command Create()
    {
        var table = new Argument<string>("table")
        {
            Description = "Load table to push, such as load.Contact",
        };

        var sobject = new Option<string>("--object")
        {
            Description = "Salesforce object to push to, such as Contact",
            Required = true,
        };

        var org = CommonOptions.Org();

        var operation = new Option<string>("--op")
        {
            Description = "What to do with each row",
            Required = true,
        };
        operation.AcceptOnlyFromAmong("insert", "update", "delete");

        var dryRun = new Option<bool>("--dry-run")
        {
            Description = "Validate the table without sending anything",
        };

        var command = new Command("push", "Push the rows of a load table to Salesforce")
        {
            table, sobject, org, operation, dryRun,
        };

        command.SetAction(result =>
        {
            var session = SalesforceCli.Connect(result.GetValue(org)!);
            using var workspace = Workspace.Open(Directory.GetCurrentDirectory());

            // Not implemented yet: report what would happen.
            var verb = result.GetValue(dryRun) ? "Would validate" : "Would push";
            var destination = $"{result.GetValue(sobject)} in {session}";
            Console.WriteLine($"{verb} {result.GetValue(table)} to {destination}");
            Console.WriteLine($"  operation: {result.GetValue(operation)}");

            return 0;
        });

        return command;
    }
}
