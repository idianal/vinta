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
            var plan = Push.Plan(load, info, op);

            var skipped = plan.Succeeded > 0
                ? $"; {Push.Rows(plan.Succeeded)} succeeded before"
                : "";

            if (plan.ToSend == 0)
            {
                Console.WriteLine($"Nothing to send from {load.Name}{skipped}");
                return 0;
            }

            var resent = op != "insert" && plan.Sending > 0
                ? $", with {Push.Rows(plan.Sending)} from an interrupted push"
                : "";
            var summary = $"{Push.Rows(plan.ToSend)} of {load.Name} to {op} in {info.Name}, " +
                $"{session}{resent}{skipped}";

            if (result.GetValue(dryRun))
            {
                Console.WriteLine($"Ready: {summary}");
                return 0;
            }

            Console.WriteLine($"Sending {summary}");

            var (job, counts) = await Push.RunAsync(
                api, workspace, load, info, op, session, plan.ToSend, cancellation);

            Console.WriteLine(
                $"Done as job {job}: {counts.Succeeded:N0} succeeded, {counts.Failed:N0} failed");

            if (counts.Failed > 0)
            {
                Console.WriteLine($"See _vinta_error in {load.Name} for the reasons.");
                return 2;
            }

            return 0;
        });

        return command;
    }
}
