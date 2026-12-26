namespace Vinta;

/// <summary>An error the user can act on. Its message is shown without a stack trace.</summary>
internal sealed class VintaException(string message) : Exception(message);
