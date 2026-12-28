namespace Vinta.Tests;

/// <summary>SQL that tests run to set up a workspace and check what is in it.</summary>
internal static class WorkspaceSql
{
    public static object? Scalar(this Workspace workspace, string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    public static void Execute(this Workspace workspace, string sql)
    {
        using var command = workspace.Connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }
}
