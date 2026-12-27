using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Vinta;

/// <summary>Gets an org's instance, username and access token from the Salesforce CLI.</summary>
internal static class SalesforceCli
{
    /// <summary>Runs sf for an alias. Throws a VintaException the user can act on.</summary>
    public static Session Connect(string alias, CancellationToken cancellation = default)
    {
        var display = Run(cancellation, "org", "display", "--json", "--target-org", alias);
        var token = Run(
            cancellation, "org", "auth", "show-access-token", "--json", "--target-org", alias);

        return ReadSession(alias, display, token);
    }

    /// <summary>Reads the JSON of sf org display and sf org auth show-access-token.</summary>
    internal static Session ReadSession(string alias, string display, string token)
    {
        var info = Result(alias, display);
        var secret = Result(alias, token);

        return new Session(
            alias,
            Text(alias, info, "instanceUrl"),
            Text(alias, info, "username"),
            Text(alias, secret, "accessToken"));
    }

    private static JsonNode Result(string alias, string output)
    {
        JsonNode? json;

        try
        {
            json = JsonNode.Parse(output);
        }
        catch (JsonException)
        {
            json = null;
        }

        if (json is null)
        {
            throw Unreadable(alias);
        }

        if ((int?)json["status"] != 0)
        {
            if ((string?)json["name"] == "NamedOrgNotFoundError")
            {
                throw new VintaException(
                    $"The Salesforce CLI has no org with alias '{alias}'. " +
                    $"Log in with: sf org login web --alias {alias}");
            }

            var message = Regex.Replace((string?)json["message"] ?? "unknown error", @"\s+", " ");
            throw new VintaException(
                $"The Salesforce CLI failed for '{alias}': {message.Trim()} " +
                $"Check the org with: sf org display --target-org {alias}");
        }

        // Success can come with a stale token. Every reply also warns about exposing the token,
        // so look for the refresh failure only.
        var warnings = json["warnings"] as JsonArray ?? [];

        if (warnings.Any(w => ((string?)w)?.Contains("Unable to refresh auth for org") == true))
        {
            throw new VintaException(
                $"The login for '{alias}' has expired. " +
                $"Log in again with: sf org login web --alias {alias}");
        }

        return json["result"] ?? throw Unreadable(alias);
    }

    private static string Text(string alias, JsonNode result, string name) =>
        (string?)result[name] is { Length: > 0 } value ? value : throw Unreadable(alias);

    private static VintaException Unreadable(string alias) => new(
        $"Could not read the Salesforce CLI's reply for '{alias}'. " +
        "Is it version 2.136 or later?");

    // Returns standard output, where sf writes its JSON on success and failure alike.
    private static string Run(CancellationToken cancellation, params string[] arguments)
    {
        var start = new ProcessStartInfo(OperatingSystem.IsWindows() ? "sf.cmd" : "sf")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (var argument in arguments)
        {
            start.ArgumentList.Add(argument);
        }

        Process process;

        try
        {
            process = Process.Start(start)!;
        }
        catch (Win32Exception)
        {
            throw new VintaException(
                "The Salesforce CLI (sf) is not installed or not on PATH. " +
                "Install it from https://developer.salesforce.com/tools/salesforcecli");
        }

        using (process)
        {
            // Read both streams so a full stderr buffer cannot block sf.
            var error = process.StandardError.ReadToEndAsync();
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit();
            error.Wait();

            // Ctrl-C reaches sf too, which then stops halfway through its reply.
            cancellation.ThrowIfCancellationRequested();

            return output;
        }
    }
}
