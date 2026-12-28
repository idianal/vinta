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
            var session = SalesforceCli.Connect(result.GetValue(org)!, cancellation);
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

                // Tables are named in lowercase, as is usual in DuckDB: raw.contact.
                var tableName = info.Name.ToLowerInvariant();
                var fields = info.PullFields.ToList();
                var columns = fields.Select(f => (f.Name, f.ColumnType)).ToList();
                var total = 0;
                var read = 0;

                var query = info.PullQuery(condition);

                var rows = api.QueryAsync(query, size => total = size, cancellation)
                    .Select(record =>
                    {
                        if (++read % 1000 == 0)
                        {
                            ShowProgress($"Pulling {info.Name}: {read:N0} of {total:N0}");
                        }

                        return fields.Select(f => f.ToValue(record[f.Name])).ToArray();
                    });

                long count;

                try
                {
                    count = await workspace.ReplaceTableAsync(
                        "raw", tableName, columns, rows, cancellation);
                }
                finally
                {
                    ShowProgress("");
                }

                var records = count == 1 ? "record" : "records";
                Console.WriteLine($"Pulled {count:N0} {info.Name} {records} into raw.{tableName}");
            }

            return 0;
        });

        return command;
    }

    // Rewrites the last line of a terminal; an empty text clears it. Logs and files get nothing.
    private static void ShowProgress(string text)
    {
        if (!Console.IsErrorRedirected)
        {
            Console.Error.Write($"\r\e[K{text}");
        }
    }
}
