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

        command.SetAction(async (result, cancellation) =>
        {
            var tableName = result.GetValue(table)!;
            var (schema, name) = SplitName(tableName);
            var op = result.GetValue(operation)!;

            var session = SalesforceCli.Connect(result.GetValue(org)!, cancellation);
            using var workspace = Workspace.Open(Directory.GetCurrentDirectory());
            using var api = new SalesforceApi(session);

            var columns = workspace.Columns(schema, name)
                ?? throw new VintaException($"The workspace has no table {tableName}.");

            var info = await api.DescribeAsync(result.GetValue(sobject)!, cancellation);
            var problems = Validation.Check(info, columns, op);

            if (problems.Count > 0)
            {
                var list = string.Concat(problems.Select(p => $"\n  - {p}"));
                throw new VintaException($"{tableName} cannot be pushed to {info.Name}:{list}");
            }

            var rows = workspace.CountRows(schema, name);
            var plan = $"{rows:N0} {(rows == 1 ? "row" : "rows")} of {tableName} " +
                $"to {op} in {info.Name}, {session}";

            if (result.GetValue(dryRun))
            {
                Console.WriteLine($"Ready: {plan}");
                return 0;
            }

            // Not implemented yet: report what would happen.
            Console.WriteLine($"Would send {plan}");

            return 0;
        });

        return command;
    }

    // load.Contact is the table Contact in the schema load; a bare name is in main.
    private static (string Schema, string Table) SplitName(string name)
    {
        var dot = name.IndexOf('.');

        return dot < 0 ? ("main", name) : (name[..dot], name[(dot + 1)..]);
    }
}
