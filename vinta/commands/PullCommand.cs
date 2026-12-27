using System.CommandLine;

namespace Vinta.Commands;

/// <summary>vinta pull: copies Salesforce records into the workspace.</summary>
internal static class PullCommand
{
    public static Command Create()
    {
        var objects = new Argument<string[]>("objects")
        {
            Description = "Salesforce objects to pull, such as Account Contact",
            Arity = ArgumentArity.OneOrMore,
        };

        var org = CommonOptions.Org();

        var where = new Option<string>("--where")
        {
            Description = "SOQL condition that limits the records pulled",
        };

        var command = new Command("pull", "Pull Salesforce records into the workspace")
        {
            objects, org, where,
        };

        command.SetAction(async (result, cancellation) =>
        {
            var session = SalesforceCli.Connect(result.GetValue(org)!);
            using var workspace = Workspace.Open(Directory.GetCurrentDirectory());
            using var api = new SalesforceApi(session);

            var condition = result.GetValue(where);

            foreach (var name in result.GetValue(objects)!)
            {
                var info = await api.DescribeAsync(name, cancellation);

                if (!info.Queryable)
                {
                    throw new VintaException($"{info.Name} cannot be queried.");
                }

                var fields = info.PullFields.ToList();
                var records = 0;

                var query = info.PullQuery(condition);

                await foreach (var record in api.QueryAsync(query, cancellation))
                {
                    // Not implemented yet: convert the values, but do not write them.
                    foreach (var field in fields)
                    {
                        field.ToValue(record[field.Name]);
                    }

                    records++;
                }

                Console.WriteLine(
                    $"Would write {records} {info.Name} records ({fields.Count} fields) " +
                    $"from {session}");
            }

            return 0;
        });

        return command;
    }
}
