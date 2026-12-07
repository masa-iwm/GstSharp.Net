using Gst;
using Gst.Base;
using Gst.GObject;

namespace GstSharp.IntegrationTests;

/// <summary>
/// A managed parser whose <c>handle_frame</c> either finishes a frame and
/// answers a positive skip size in the same call, which the binding refuses
/// because the base class asserts on the pair, or - with
/// <see cref="Alternate"/> set - finishes a frame with a skip size of zero and
/// answers the skip on its own in the next call, which is the legal way to do
/// both.
/// </summary>
internal sealed class ProbeSkipAfterFinishParse : BaseParse
{
    /// <summary>The <c>GType</c> name, unique in the process.</summary>
    internal const string GTypeName = "GstSharpTestProbeSkipAfterFinishParse";

    /// <summary>The number of bytes every finished frame consumes.</summary>
    internal const int FrameSize = 64;

    /// <summary>The number of bytes the alternating parser skips on its own.</summary>
    internal const int SkipSize = 16;

    private static readonly PadTemplate SinkTemplate = ProbeTemplates.Any("sink", PadDirection.Sink);

    private static readonly PadTemplate SrcTemplate = ProbeTemplates.Any("src", PadDirection.Src);

    private static readonly SubclassType Definition = DefineSubclass(
        GTypeName,
        ConfigureClass,
        HandleFrameOverride,
        SetSinkCapsOverride);

    private int _calls;
    private int _conflicts;
    private int _finished;
    private int _skips;
    private bool _skipNext;

    /// <summary>Creates a managed parser that finishes and skips.</summary>
    internal ProbeSkipAfterFinishParse()
        : base(Definition.NewInstance())
    {
    }

    /// <summary>
    /// Gets or sets whether the parser finishes and skips in separate calls
    /// rather than in the same one.
    /// </summary>
    internal bool Alternate { get; set; }

    /// <summary>
    /// Gets or sets the flow return the override answers beside the skip size
    /// when it finishes and skips in the same call; <see cref="FlowReturn.Ok"/>
    /// answers what <c>FinishFrame</c> answered.
    /// </summary>
    internal FlowReturn Answer { get; set; } = FlowReturn.Ok;

    /// <summary>Gets how often the override was called.</summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>Gets how often the override finished a frame and answered a skip in the same call.</summary>
    internal int Conflicts => Volatile.Read(ref _conflicts);

    /// <summary>Gets how often the alternating override finished a frame.</summary>
    internal int Finished => Volatile.Read(ref _finished);

    /// <summary>Gets how often the alternating override answered a skip on its own.</summary>
    internal int Skips => Volatile.Read(ref _skips);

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

        skipsize = 0;
        _ = Interlocked.Increment(ref _calls);
        using Gst.Buffer? input = frame.GetBuffer();
        if (input is null)
        {
            return FlowReturn.Error;
        }

        nuint available = input.GetSize();

        if (Alternate)
        {
            if (_skipNext)
            {
                // A skip on its own, right after a call that finished a frame.
                if (available < SkipSize)
                {
                    return FlowReturn.Ok;
                }

                _skipNext = false;
                _ = Interlocked.Increment(ref _skips);
                skipsize = SkipSize;
                return FlowReturn.Ok;
            }

            if (available < FrameSize)
            {
                return FlowReturn.Ok;
            }

            _skipNext = true;
            _ = Interlocked.Increment(ref _finished);

            // The skip size stays zero.
            return FinishFrame(frame, FrameSize);
        }

        if (available < FrameSize)
        {
            return FlowReturn.Ok;
        }

        FlowReturn flow = FinishFrame(frame, FrameSize);
        _ = Interlocked.Increment(ref _conflicts);

        // What C asserts on.
        skipsize = 1;
        return Answer == FlowReturn.Ok ? flow : Answer;
    }

    private static void ConfigureClass(ClassConfig config)
    {
        config.SetMetadata(
            "GstSharp probe skip after finish parser",
            "Codec/Parser",
            "Finishes a frame and skips, in the same call or in separate ones",
            "GstSharp.Net integration tests");

        config.AddPadTemplate(SinkTemplate);
        config.AddPadTemplate(SrcTemplate);
    }
}
