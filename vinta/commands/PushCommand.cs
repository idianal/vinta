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
            var op = result.GetValue(operation)!;

            if (Validation.CheckName(result.GetValue(table)!, op) is { } mismatch)
            {
                throw new VintaException(mismatch);
            }

            var session = SalesforceCli.Connect(result.GetValue(org)!, cancellation);
            using var workspace = Workspace.Open(Directory.GetCurrentDirectory());
            using var api = new SalesforceApi(session);

            var load = LoadTable.Find(workspace, result.GetValue(table)!);
            var info = await api.DescribeAsync(result.GetValue(sobject)!, cancellation);
            var problems = Validation.Check(info, load.Columns, op);

            if (problems.Count > 0)
            {
                var list = string.Concat(problems.Select(p => $"\n  - {p}"));
                throw new VintaException($"{load.Name} cannot be pushed to {info.Name}:{list}");
            }

            var sending = load.CountWithStatus(LoadTable.Sending);

            if (op == "insert" && sending > 0)
            {
                throw new VintaException(
                    $"{Rows(sending)} of {load.Name} are still sending from an interrupted " +
                    "push, and Salesforce may have created their records. Check the target, " +
                    "then mark each of these rows:\n" +
                    "  - created:     _vinta_status = 'succeeded', _vinta_id = the record's Id\n" +
                    "  - not created: _vinta_status = NULL, to send it again");
            }

            var toSend = load.CountToSend(op);
            var succeeded = load.CountWithStatus(LoadTable.Succeeded);
            var skipped = succeeded > 0 ? $"; {Rows(succeeded)} succeeded before" : "";

            if (toSend == 0)
            {
                Console.WriteLine($"Nothing to send from {load.Name}{skipped}");
                return 0;
            }

            var resent = op != "insert" && sending > 0
                ? $", with {Rows(sending)} from an interrupted push"
                : "";
            var plan = $"{Rows(toSend)} of {load.Name} to {op} in {info.Name}, {session}" +
                $"{resent}{skipped}";

            if (result.GetValue(dryRun))
            {
                Console.WriteLine($"Ready: {plan}");
                return 0;
            }

            load.AddResultColumns();
            Console.WriteLine($"Sending {plan}");

            var (saved, failed) = await Push.RunAsync(api, load, info, op, cancellation);
            Console.WriteLine($"Done: {saved:N0} succeeded, {failed:N0} failed");

            if (failed > 0)
            {
                Console.WriteLine($"See _vinta_error in {load.Name} for the reasons.");
                return 2;
            }

            return 0;
        });

        return command;
    }

    private static string Rows(long count) => $"{count:N0} {(count == 1 ? "row" : "rows")}";
}
