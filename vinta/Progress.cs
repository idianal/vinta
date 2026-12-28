namespace Vinta;

/// <summary>A progress line on standard error, shown only in a terminal.</summary>
internal static class Progress
{
    // Rewrites the last line of a terminal; an empty text clears it. Logs and files get nothing.
    public static void Show(string text)
    {
        if (!Console.IsErrorRedirected)
        {
            Console.Error.Write($"\r\e[K{text}");
        }
    }

    public static void Clear() => Show("");
}
