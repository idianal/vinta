using DuckDB.NET.Data;

namespace Vinta;

/// <summary>Sends a load table's rows to Salesforce, one request at a time.</summary>
internal static class Push
{
    public const int BatchSize = 200;

    // How a job stands in meta.jobs.
    public const string Running = "running";
    public const string Finished = "finished";
    public const string Stopped = "stopped";
    public const string Error = "error";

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

        switch (load.EarlierPush(operation))
        {
            case { JobId: { } jobId, Operation: var earlier }:
                throw new VintaException(
                    $"{load.Name} was pushed with {earlier} before (job {jobId}). A table " +
                    $"serves one operation: {operation} from a separate table, such as " +
                    $"load.{info.Name.ToLowerInvariant()}_{operation}.");

            case { }:
                throw new VintaException(
                    $"{load.Name} holds results of a push this workspace has no job for, so " +
                    "vinta cannot tell what they mean. Drop its _vinta_ columns to push its " +
                    "rows as new.");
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
    /// finished, stopped (Ctrl-C) or error. A job's counts come from the rows that name it.
    /// </summary>
    public static async Task<PushOutcome> RunAsync(
        SalesforceApi api,
        Workspace workspace,
        LoadTable load,
        ObjectInfo info,
        string operation,
        Session session,
        long toSend,
        CancellationToken stop)
    {
        load.AddResultColumns();

        var job = StartJob(workspace, load, info, operation, session);

        try
        {
            await SendRowsAsync(api, load, info, operation, job, toSend, stop);
        }
        catch (Exception e)
        {
            // The error that stopped the push is the one to report. If the job's end cannot
            // be written either, the job stays running, as after a kill.
            try
            {
                FinishJob(workspace, load, job, e is OperationCanceledException ? Stopped : Error);
            }
            catch (DuckDBException)
            {
            }

            throw;
        }
        finally
        {
            Progress.Clear();
        }

        return new PushOutcome(job, FinishJob(workspace, load, job, Finished));
    }

    public static string Rows(long count) => $"{count:N0} {(count == 1 ? "row" : "rows")}";

    // Sends the rows one request at a time and writes each result back into its row.
    private static async Task SendRowsAsync(
        SalesforceApi api,
        LoadTable load,
        ObjectInfo info,
        string operation,
        long jobId,
        long toSend,
        CancellationToken stop)
    {
        var sent = SentColumns(load, info, operation);
        long after = -1;
        long count = 0;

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

            var results = await SaveAsync(api, load, info, operation, batch);

            load.WriteResults(batch.Zip(results, (row, result) => result.Success
                ? new RowResult(
                    row.RowId,
                    LoadTable.Succeeded,
                    operation == "delete" ? null : result.Id,
                    null)
                : new RowResult(row.RowId, LoadTable.Failed, null, result.ErrorText)));

            count += batch.Count;
            Progress.Show($"Pushing {load.Name}: {count:N0} of {toSend:N0}");
        }
    }

    // Records the start of a push in meta.jobs and gives its job id.
    private static long StartJob(
        Workspace workspace,
        LoadTable load,
        ObjectInfo info,
        string operation,
        Session session)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = $"""
            INSERT INTO meta.jobs
                (load_table, object, operation, org_alias, username, started_at, status)
            VALUES (?, ?, ?, ?, ?, now(), '{Running}')
            RETURNING job_id
            """;

        string[] values = [load.Name, info.Name, operation, session.Alias, session.Username];

        foreach (var value in values)
        {
            command.Parameters.Add(new DuckDBParameter(value));
        }

        return (long)command.ExecuteScalar()!;
    }

    // Records how a job ended, with counts taken from the rows that name it.
    private static PushCounts FinishJob(
        Workspace workspace,
        LoadTable load,
        long jobId,
        string status)
    {
        var counts = load.JobCounts(jobId);

        using var command = workspace.Connection.CreateCommand();
        command.CommandText = """
            UPDATE meta.jobs
            SET finished_at = now(), status = ?,
                rows_sent = ?, rows_succeeded = ?, rows_failed = ?
            WHERE job_id = ?
            """;

        object[] values = [status, counts.Sent, counts.Succeeded, counts.Failed, jobId];

        foreach (var value in values)
        {
            command.Parameters.Add(new DuckDBParameter(value));
        }

        command.ExecuteNonQuery();

        return counts;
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

/// <summary>How many rows a push sent, and how many of them succeeded or failed.</summary>
internal sealed record PushCounts(long Sent, long Succeeded, long Failed);

/// <summary>What a push would send: rows to send, rows left sending, rows that succeeded.</summary>
internal sealed record PushPlan(long ToSend, long Sending, long Succeeded);

/// <summary>The job a push ran as, and its counts.</summary>
internal sealed record PushOutcome(long JobId, PushCounts Counts);
