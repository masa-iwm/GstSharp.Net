using Gst;
using Gst.Base;
using Gst.GObject;

namespace GstSharp.IntegrationTests;

/// <summary>
/// A managed parser whose <c>handle_frame</c> leaves the frame it was handed
/// without a buffer - finished with a size of zero and an output buffer,
/// dropped, pushed or cleared - and then answers a skip size of zero, throws
/// or answers a negative skip size. Before GStreamer 1.28.9, and on the
/// 1.29.1 and 1.29.2 development releases, the base class reads the missing
/// buffer once such a call ends with nothing skipped and nothing consumed,
/// unless the binding has put an empty one there.
/// </summary>
internal sealed class ProbeEmptiedFrameParse : BaseParse
{
    /// <summary>The <c>GType</c> name, unique in the process.</summary>
    internal const string GTypeName = "GstSharpTestProbeEmptiedFrameParse";

    /// <summary>The number of bytes every ordinarily finished frame consumes.</summary>
    internal const int FrameSize = 64;

    /// <summary>The number of calls that empty the frame when the parser answers a skip size of zero.</summary>
    internal const int Limit = 3;

    /// <summary>The message of the exception the parser throws after it emptied the frame.</summary>
    internal const string ThrownMessage = "ProbeEmptiedFrameParse threw after it emptied the frame.";

    private static readonly PadTemplate SinkTemplate = ProbeTemplates.Any("sink", PadDirection.Sink);

    private static readonly PadTemplate SrcTemplate = ProbeTemplates.Any("src", PadDirection.Src);

    private static readonly SubclassType Definition = DefineSubclass(
        GTypeName,
        ConfigureClass,
        HandleFrameOverride,
        SetSinkCapsOverride);

    private int _calls;
    private int _emptied;
    private int _finished;

    /// <summary>Creates a managed parser that empties the frames it is handed.</summary>
    internal ProbeEmptiedFrameParse()
        : base(Definition.NewInstance())
    {
    }

    /// <summary>How the parser leaves the frame it was handed without a buffer.</summary>
    internal enum Route
    {
        /// <summary><c>FinishFrame</c> with a size of zero and an output buffer: the frame is pushed.</summary>
        FinishZero,

        /// <summary>The same with the drop flag: the frame is dropped.</summary>
        DropZero,

        /// <summary><c>PushFrame</c> on the frame it was handed.</summary>
        PushHanded,

        /// <summary><c>SetBuffer(null)</c>.</summary>
        ClearBuffer,
    }

    /// <summary>What the parser does once it emptied the frame.</summary>
    internal enum Then
    {
        /// <summary>Answers a skip size of zero, for the first <see cref="Limit"/> calls only.</summary>
        AnswerZero,

        /// <summary>Throws an <see cref="InvalidOperationException"/>.</summary>
        Throw,

        /// <summary>Answers a negative skip size, which the binding refuses.</summary>
        NegativeSkip,
    }

    /// <summary>Gets or sets how the parser empties the frame.</summary>
    internal Route EmptyBy { get; set; }

    /// <summary>Gets or sets what the parser does once it emptied the frame.</summary>
    internal Then Afterwards { get; set; }

    /// <summary>Gets how often the override was called.</summary>
    internal int Calls => Volatile.Read(ref _calls);

    /// <summary>Gets how often the override left the frame without a buffer.</summary>
    internal int Emptied => Volatile.Read(ref _emptied);

    /// <summary>Gets how often the override finished a frame of <see cref="FrameSize"/> bytes.</summary>
    internal int Finished => Volatile.Read(ref _finished);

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
        int call = Interlocked.Increment(ref _calls);
        nuint available;
        using (Gst.Buffer? input = frame.GetBuffer())
        {
            if (input is null)
            {
                return FlowReturn.Error;
            }

            available = input.GetSize();
        }

        if (Afterwards != Then.AnswerZero || call <= Limit)
        {
            FlowReturn flow = FlowReturn.Ok;
            if (EmptyBy is Route.FinishZero or Route.DropZero)
            {
                if (EmptyBy == Route.DropZero)
                {
                    frame.AddFlags(BaseParseFrameFlags.Drop);
                }

                frame.SetOutBuffer(Gst.Buffer.NewAllocate(null, 8, null)
                    ?? throw new InvalidOperationException("The output buffer could not be allocated."));
                flow = FinishFrame(frame, 0);
            }
            else if (EmptyBy == Route.PushHanded)
            {
                flow = PushFrame(frame);
            }
            else
            {
                frame.SetBuffer(null);
            }

            _ = Interlocked.Increment(ref _emptied);
            if (Afterwards == Then.Throw)
            {
                throw new InvalidOperationException(ThrownMessage);
            }

            if (Afterwards == Then.NegativeSkip)
            {
                skipsize = -1;
            }

            // The skip size is zero and nothing was consumed.
            return flow;
        }

        if (available < FrameSize)
        {
            return FlowReturn.Ok;
        }

        _ = Interlocked.Increment(ref _finished);
        return FinishFrame(frame, FrameSize);
    }

    private static void ConfigureClass(ClassConfig config)
    {
        config.SetMetadata(
            "GstSharp probe emptied frame parser",
            "Codec/Parser",
            "Leaves the frame it is handed without a buffer",
            "GstSharp.Net integration tests");

        config.AddPadTemplate(SinkTemplate);
        config.AddPadTemplate(SrcTemplate);
    }
}
