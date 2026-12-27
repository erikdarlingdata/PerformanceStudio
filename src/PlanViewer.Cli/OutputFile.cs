using PlanViewer.Core.Output;

namespace PlanViewer.Cli;

/// <summary>Writes an output file, UTF-8 with no byte order mark, through <see cref="StagedFile"/>.</summary>
internal static class OutputFile
{
    public static Task WriteAsync(string path, string text) =>
        WriteAsync(path, writer => writer.Write(text));

    public static Task WriteAsync(string path, Action<TextWriter> write) =>
        Task.Run(() => StagedFile.Write(path, stream =>
        {
            using var writer = new StreamWriter(stream, leaveOpen: true);
            write(writer);
        }));
}
