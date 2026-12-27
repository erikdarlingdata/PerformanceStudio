namespace PlanViewer.Core.Services;

/// <summary>Cuts text for display without splitting a character that takes two UTF-16 units, such as an emoji.</summary>
internal static class TextCut
{
    /// <summary>
    /// The first <paramref name="length"/> UTF-16 units of <paramref name="text"/>, or one fewer when the last of
    /// them is the first half of a pair. The whole text when it is no longer than that.
    /// </summary>
    public static string Head(string text, int length)
    {
        if (text.Length <= length)
            return text;

        return text[..(length > 0 && char.IsHighSurrogate(text[length - 1]) ? length - 1 : length)];
    }
}
