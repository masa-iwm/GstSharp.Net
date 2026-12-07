using Gst;
using Gst.Base;
using Gst.GObject;

namespace GstSharp.IntegrationTests;

/// <summary>
/// A managed parser whose <c>handle_frame</c> answers a negative skip size and
/// finishes nothing, which the binding refuses: the trampoline reports the
/// answer through the exception trap and the slot answers
/// <see cref="FlowReturn.Error"/> whatever the override answered.
/// </summary>
internal sealed class ProbeNegativeSkipParse : BaseParse
{
    /// <summary>The <c>GType</c> name, unique in the process.</summary>
    internal const string GTypeName = "GstSharpTestProbeNegativeSkipParse";

    private static readonly PadTemplate SinkTemplate = ProbeTemplates.Any("sink", PadDirection.Sink);

    private static readonly PadTemplate SrcTemplate = ProbeTemplates.Any("src", PadDirection.Src);

    private static readonly SubclassType Definition = DefineSubclass(
        GTypeName,
        ConfigureClass,
        HandleFrameOverride,
        SetSinkCapsOverride);

    private int _calls;

    /// <summary>Creates a managed parser that answers a negative skip size.</summary>
    internal ProbeNegativeSkipParse()
        : base(Definition.NewInstance())
    {
    }

    /// <summary>Gets or sets the flow return the override answers beside the skip size.</summary>
    internal FlowReturn Answer { get; set; } = FlowReturn.Ok;

    /// <summary>Gets how often the override was called.</summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <inheritdoc/>
    protected override bool OnSetSinkCaps(Caps caps)
    {
        ArgumentNullException.ThrowIfNull(caps);

        // GstBaseParse leaves the slot empty, so this is the value the library
        // reads an empty one as rather than an implementation being extended.
        _ = ChainUpSetSinkCaps(caps);

        // GstBaseParse pushes nothing until the src pad has caps of its own; a
        // parser that does not change the format says so by handing the sink
        // caps on.
        using Pad? src = GetStaticPad("src");

        return src is not null && src.PushEvent(Event.NewCaps(caps));
    }

    /// <inheritdoc/>
    protected override FlowReturn OnHandleFrame(BaseParseFrame frame, out int skipsize)
    {
        ArgumentNullException.ThrowIfNull(frame);

        _ = Interlocked.Increment(ref _calls);

        // No skip size means anything below zero, and nothing is finished.
        skipsize = -1;
        return Answer;
    }

    private static void ConfigureClass(ClassConfig config)
    {
        config.SetMetadata(
            "GstSharp probe negative skip parser",
            "Codec/Parser",
            "Answers a negative skip size for every frame",
            "GstSharp.Net integration tests");

        config.AddPadTemplate(SinkTemplate);
        config.AddPadTemplate(SrcTemplate);
    }
}
