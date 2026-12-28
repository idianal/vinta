namespace Vinta;

/// <summary>Sends a load table's rows to Salesforce, one request at a time.</summary>
internal static class Push
{
    public const int BatchSize = 200;

    /// <summary>Sends every row to send and writes each result back into its row.</summary>
    public static async Task<(long Succeeded, long Failed)> RunAsync(
        SalesforceApi api,
        LoadTable load,
        ObjectInfo info,
        string operation,
        CancellationToken stop)
    {
        var sent = SentColumns(load, info, operation);
        long after = -1;
        long succeeded = 0;
        long failed = 0;

        while (true)
        {
            // Ctrl-C stops the push between requests, never during one.
            stop.ThrowIfCancellationRequested();

            // Only rows after the last batch, so rows that fail now are not sent twice.
            var batch = load.ReadBatch(operation, sent, after, BatchSize);

            if (batch.Count == 0)
            {
                return (succeeded, failed);
            }

            after = batch[^1].RowId;
            load.MarkSending(batch.Select(r => r.RowId));

            var results = await SaveAsync(api, load, info, operation, batch);

            load.WriteResults(batch.Zip(results, (row, result) => result.Success
                ? new RowResult(
                    row.RowId, LoadTable.Succeeded, operation == "delete" ? null : result.Id, null)
                : new RowResult(row.RowId, LoadTable.Failed, null, result.ErrorText)));

            succeeded += results.Count(r => r.Success);
            failed += results.Count(r => !r.Success);
        }
    }

    private static async Task<List<SaveResult>> SaveAsync(
        SalesforceApi api,
        LoadTable load,
        ObjectInfo info,
        string operation,
        List<PushRow> batch)
    {
        try
        {
            var records = batch.Select(r => r.Record).ToList();

            return await api.SaveAsync(operation, info.Name, records, CancellationToken.None);
        }
        catch (RejectedException e)
        {
            // Salesforce saved nothing: the rows failed, and the next push sends them again.
            load.WriteResults(
                batch.Select(r => new RowResult(r.RowId, LoadTable.Failed, null, e.Message)));

            throw new VintaException(e.Message);
        }
        catch (VintaException e)
        {
            // No answer: Salesforce may have saved the rows, so they stay sending.
            var next = operation == "insert"
                ? "Check the target for them before pushing again."
                : "The next push sends them again.";

            throw new VintaException(
                $"{e.Message}\nThe {batch.Count} rows of that request stay sending, because " +
                $"Salesforce may have saved them. {next}");
        }
    }

    // Each column to send, with its field's name as describe spells it. A delete sends the Id.
    private static List<(string Column, string Field)> SentColumns(
        LoadTable load,
        ObjectInfo info,
        string operation)
    {
        var fields = info.Fields.ToDictionary(f => f.Name, StringComparer.OrdinalIgnoreCase);
        var columns = load.Columns.Where(c => !c.StartsWith('_'));

        if (operation == "delete")
        {
            columns = columns.Where(c => c.Equals("Id", StringComparison.OrdinalIgnoreCase));
        }

        return columns.Select(c => (c, fields[c].Name)).ToList();
    }
}
