using DuckDB.NET.Data;

namespace Vinta;

/// <summary>Sends a load table's rows to Salesforce, one request at a time.</summary>
internal static class Push
{
    public const int BatchSize = 200;

    /// <summary>
    /// Checks a push before anything is sent and works out what it would send. Throws a
    /// VintaException when the push must not go ahead.
    /// </summary>
    public static PushPlan Plan(LoadTable load, ObjectInfo info, string operation)
    {
        var problems = Validation.Check(info, load.Columns, operation);

        if (problems.Count > 0)
        {
            var list = string.Concat(problems.Select(p => $"\n  - {p}"));
            throw new VintaException($"{load.Name} cannot be pushed to {info.Name}:{list}");
        }

        if (load.EarlierPush(operation) is { } earlier)
        {
            var before = earlier.JobId is { } jobId
                ? $"was pushed with {earlier.Operation} before (job {jobId})"
                : "holds results of a push this workspace has no job for";

            throw new VintaException(
                $"{load.Name} {before}. A table serves one operation: {operation} from a " +
                $"separate table, such as load.{info.Name.ToLowerInvariant()}_{operation}.");
        }

        var sending = load.CountWithStatus(LoadTable.Sending);

        // Sending these again could create their records twice.
        if (operation == "insert" && sending > 0)
        {
            throw new VintaException(
                $"{Rows(sending)} of {load.Name} are still sending from an interrupted " +
                "push, and Salesforce may have created their records. Check the target, " +
                "then mark each of these rows:\n" +
                "  - created:     _vinta_status = 'succeeded', _vinta_id = the record's Id\n" +
                "  - not created: _vinta_status = NULL, to send it again");
        }

        return new PushPlan(
            load.CountToSend(operation), sending, load.CountWithStatus(LoadTable.Succeeded));
    }

    /// <summary>
    /// Sends every row to send under a new job in meta.jobs, and records how the job ended:
    /// finished, stopped (Ctrl-C) or error.
    /// </summary>
    public static async Task<PushOutcome> RunAsync(
        SalesforceApi api,
        Workspace workspace,
        LoadTable load,
        ObjectInfo info,
        string operation,
        Session session,
        CancellationToken stop)
    {
        load.AddResultColumns();

        var job = workspace.StartJob(
            load.Name, info.Name, operation, session.Alias, session.Username);
        var counts = new PushCounts();

        try
        {
            await SendRowsAsync(api, load, info, operation, job, counts, stop);
        }
        catch (Exception e)
        {
            // The error that stopped the push is the one to report. If the job's end cannot
            // be written either, the job stays running, as after a kill.
            try
            {
                var status = e is OperationCanceledException ? "stopped" : "error";
                workspace.FinishJob(job, status, counts);
            }
            catch (DuckDBException)
            {
            }

            throw;
        }

        workspace.FinishJob(job, "finished", counts);

        return new PushOutcome(job, counts);
    }

    public static string Rows(long count) => $"{count:N0} {(count == 1 ? "row" : "rows")}";

    // Sends the rows one request at a time and writes each result back into its row. Counts
    // are kept up to date as it goes, so they are right even when the push stops.
    private static async Task SendRowsAsync(
        SalesforceApi api,
        LoadTable load,
        ObjectInfo info,
        string operation,
        long jobId,
        PushCounts counts,
        CancellationToken stop)
    {
        var sent = SentColumns(load, info, operation);
        var total = load.CountToSend(operation);
        long after = -1;

        try
        {
            while (true)
            {
                // Ctrl-C stops the push between requests, never during one.
                stop.ThrowIfCancellationRequested();

                // Only rows after the last batch, so rows that fail now are not sent twice.
                var batch = load.ReadBatch(operation, sent, after, BatchSize);

                if (batch.Count == 0)
                {
                    return;
                }

                after = batch[^1].RowId;
                load.MarkSending(batch.Select(r => r.RowId), jobId);
                counts.Sent += batch.Count;

                var results = await SaveAsync(api, load, info, operation, batch, counts);

                load.WriteResults(batch.Zip(results, (row, result) => result.Success
                    ? new RowResult(
                        row.RowId,
                        LoadTable.Succeeded,
                        operation == "delete" ? null : result.Id,
                        null)
                    : new RowResult(row.RowId, LoadTable.Failed, null, result.ErrorText)));

                counts.Succeeded += results.Count(r => r.Success);
                counts.Failed += results.Count(r => !r.Success);

                Progress.Show($"Pushing {load.Name}: {counts.Sent:N0} of {total:N0}");
            }
        }
        finally
        {
            Progress.Clear();
        }
    }

    private static async Task<List<SaveResult>> SaveAsync(
        SalesforceApi api,
        LoadTable load,
        ObjectInfo info,
        string operation,
        List<PushRow> batch,
        PushCounts counts)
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
            counts.Failed += batch.Count;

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

/// <summary>How many rows a push sent, and how many of them succeeded or failed.</summary>
internal sealed class PushCounts
{
    public long Sent { get; set; }

    public long Succeeded { get; set; }

    public long Failed { get; set; }
}

/// <summary>What a push would send: rows to send, rows left sending, rows that succeeded.</summary>
internal sealed record PushPlan(long ToSend, long Sending, long Succeeded);

/// <summary>The job a push ran as, and its counts.</summary>
internal sealed record PushOutcome(long JobId, PushCounts Counts);
