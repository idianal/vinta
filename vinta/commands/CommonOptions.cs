using System.CommandLine;

namespace Vinta.Commands;

/// <summary>Options shared by several commands.</summary>
internal static class CommonOptions
{
    /// <summary>Creates the required --org option. Each command needs its own instance.</summary>
    public static Option<string> Org() => new("--org")
    {
        Description = "Alias of the org, as the Salesforce CLI knows it",
        Required = true,
    };
}
