using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace PlanViewer.Core.Output;

/// <summary>
/// Writes an <see cref="AnalysisResult"/> as JSON: call <see cref="Serialize{T}"/>, not
/// JsonSerializer, so the writing gets a stack that holds it.
///
/// <para>How deep a serializer must be willing to go to write an <see cref="AnalysisResult"/>, in ONE place
/// because every writer of this object needs the same answer and none of them can tell when they got it
/// wrong.</para>
///
/// <para><b>Why this exists (#430).</b> <see cref="System.Text.Json"/> defaults <c>MaxDepth</c> to 64 and
/// throws when a graph exceeds it. <see cref="OperatorResult.Children"/> nests once per operator, and each
/// level costs two JSON levels (the object, then the array), so a plan roughly 30 operators deep exhausts
/// the default. Clicking "Advice for Robots" on a large plan therefore threw a <c>JsonException</c> out of
/// an Avalonia click handler, which Avalonia does not guard, and the process died with no dialog and no
/// log entry the user could act on.</para>
///
/// <para><b>Why raising it is safe here, which is the part worth checking before copying this.</b> The
/// exception message reads "A possible object cycle was detected. This can either be due to a cycle or if
/// the object depth is larger than the maximum allowed depth of 64", and those two causes want opposite
/// fixes: raising the limit on a genuine cycle just moves the crash. The serialized graph is
/// <see cref="OperatorResult"/>, which has <c>Children</c> and no parent link, so it is a tree and the
/// depth reading is the right one. Note that the INTERNAL model this is mapped from,
/// <c>PlanViewer.Core.Models.PlanNode</c>, DOES carry a <c>Parent</c> back-reference that the parser
/// populates — so if anything ever serializes <c>PlanNode</c> directly, that is a real cycle and needs
/// <c>[JsonIgnore]</c> on <c>Parent</c> rather than a bigger number.</para>
///
/// <para><b>The number is headroom, not a guarantee</b>, and it is deliberately paired with a caller-side
/// guard. 1024 covers about 500 nested operators against the ~30 that used to fail, which is far past any
/// plan seen in the field; a plan deeper than that now surfaces as a message instead of terminating the
/// process, because a serialization limit should never be able to take the app down.</para>
/// </summary>
public static class AnalysisJson
{
    /// <summary>Depth ceiling for every serializer that writes an <see cref="AnalysisResult"/>.</summary>
    public const int MaxDepth = 1024;

    /* The serializer calls itself for each JSON level, up to MaxDepth of them, and a stack overflow
       cannot be caught: it ends the process. Measured for a tree at MaxDepth on Windows x64, the
       writing takes 400 KB of stack with the serializer's precompiled code, 464 KB once the runtime
       has optimized it again, and up to 912 KB while it is compiled unoptimized. That is too close
       to the 1 MB of the UI thread and the CLI's main thread, which also hold their own frames: a
       test run died there. Only what is used of this is committed. */
    private const int StackBytes = 16 * 1024 * 1024;

    /// <summary>
    /// <see cref="JsonSerializer.Serialize{TValue}(TValue, JsonSerializerOptions)"/> for anything
    /// that holds an analysis, on a thread of its own. An exception, such as the
    /// <see cref="JsonException"/> for a tree past <see cref="MaxDepth"/>, is thrown again here.
    ///
    /// <para>Blazor WebAssembly cannot start a thread, so the web viewer writes on the calling
    /// thread. Its interpreter keeps the serializer's frames on a stack of its own, and MaxDepth
    /// stops the writing long before that one is full.</para>
    /// </summary>
    public static string Serialize<T>(T value, JsonSerializerOptions options, CancellationToken cancellationToken = default)
    {
        if (OperatingSystem.IsBrowser())
            return Write(value, options, cancellationToken);

        string? json = null;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                json = Write(value, options, cancellationToken);
            }
            catch (Exception exception)
            {
                // Unhandled on this thread, it would end the process
                failure = ExceptionDispatchInfo.Capture(exception);
            }
        }, StackBytes)
        {
            IsBackground = true,
            Name = "Analysis JSON"
        };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return json!;
    }

    private static string Write<T>(T value, JsonSerializerOptions options, CancellationToken cancellationToken)
    {
        if (!cancellationToken.CanBeCanceled)
            return JsonSerializer.Serialize(value, options);

        /* Only the stream overload looks at the token while it writes. A MemoryStream takes each
           write at once, so all of it stays on this thread. */
        using var output = new MemoryStream();
        JsonSerializer.SerializeAsync(output, value, options, cancellationToken).GetAwaiter().GetResult();
        return Encoding.UTF8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    /// <summary>
    /// What to tell the user when writing an analysis fails with a <see cref="JsonException"/>. The
    /// operator tree has no cycles (see above), so the cause is depth: the parser accepts plans up to
    /// 1,000 operator levels, and each level costs two JSON levels. The serializer's own message
    /// blames "a possible object cycle", which sends the reader the wrong way (#589).
    /// </summary>
    public const string TooDeepMessage =
        "The plan is too deeply nested to write as JSON (more than about 500 operator levels).";

    /// <summary>
    /// The indented options the UI writes advice with. Matches what the call sites built inline before
    /// #430 — <c>WriteIndented</c> only — so the emitted JSON is unchanged apart from no longer failing
    /// partway down a deep tree.
    /// </summary>
    public static readonly JsonSerializerOptions Indented = new()
    {
        WriteIndented = true,
        MaxDepth = MaxDepth,
    };

    /// <summary>
    /// What the CLI writes analysis files with — same as <see cref="Indented"/> plus dropping nulls,
    /// which is what keeps `analyze --json` output readable.
    ///
    /// <para>These live here rather than on the commands because the commands each built their own
    /// copy, and that is precisely how <c>querystore</c> was left behind when #430 was fixed: the
    /// depth ceiling was made a shared constant, but the OPTIONS were still duplicated, so adding
    /// <c>MaxDepth</c> to the two sets in AnalyzeCommand silently did nothing for the identical pair
    /// in QueryStoreCommand. A shared constant only helps the call sites that remember to reference
    /// it. Sharing the options instead is what makes the next command unable to get it wrong.</para>
    /// </summary>
    public static readonly JsonSerializerOptions IndentedWithoutNulls = new()
    {
        WriteIndented = true,
        MaxDepth = MaxDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The unindented counterpart to <see cref="IndentedWithoutNulls"/>, for --compact.</summary>
    public static readonly JsonSerializerOptions CompactWithoutNulls = new()
    {
        MaxDepth = MaxDepth,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// The share wire format: default JSON in every respect except the depth ceiling.
    ///
    /// <para>#431 raised the ceiling for "every writer of this object", and the web share
    /// endpoints turned out to be three more writers nobody listed: the upload serialized the
    /// analysis with inline default options, and loading a share back parsed and deserialized it
    /// at the default 64 again — so a deep-but-real plan (~30 nested operators) analyzed fine on
    /// screen and then failed to Share, or shared and failed to open, with an "object cycle"
    /// message pointing at the wrong cause. This is deliberately NOT one of the WithoutNulls
    /// variants: shares already in the database were written with default formatting, and the fix
    /// is the ceiling, not a wire-format change riding along with it. Used for both directions —
    /// deserializers enforce MaxDepth too, and a share that was legal to write must be legal to
    /// read back.</para>
    /// </summary>
    public static readonly JsonSerializerOptions Wire = new()
    {
        MaxDepth = MaxDepth,
    };

    /// <summary>
    /// The same ceiling for <see cref="System.Text.Json.JsonDocument.Parse(string, JsonDocumentOptions)"/>
    /// call sites: JsonDocumentOptions is a separate type with its own default MaxDepth of 64, so a
    /// reader that picks a share apart with JsonDocument before deserializing — which is exactly
    /// what loading a share does — hits the same wall the serializer options alone cannot fix.
    /// </summary>
    public static readonly JsonDocumentOptions Document = new()
    {
        MaxDepth = MaxDepth,
    };
}
