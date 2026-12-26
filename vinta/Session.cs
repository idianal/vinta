namespace Vinta;

/// <summary>Access to a Salesforce org for the length of one command.</summary>
internal sealed record Session(
    string Alias,
    string InstanceUrl,
    string Username,
    string AccessToken)
{
    // A record prints every property by default: keep the token out of logs and messages.
    public override string ToString() => $"{Alias} ({Username})";
}
