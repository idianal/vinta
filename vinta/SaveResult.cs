namespace Vinta;

/// <summary>What sObject Collections says about one record of a save.</summary>
internal sealed record SaveResult(string? Id, bool Success, List<SaveError>? Errors)
{
    /// <summary>The errors on one line, such as "REQUIRED_FIELD_MISSING: ...".</summary>
    public string ErrorText => Errors is { Count: > 0 }
        ? string.Join("; ", Errors.Select(e => $"{e.StatusCode}: {e.Message}"))
        : "no details given";
}

internal sealed record SaveError(string StatusCode, string Message);

/// <summary>Salesforce refused a whole request and saved none of its records.</summary>
internal sealed class RejectedException(string message) : Exception(message);
