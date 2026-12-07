extern alias gstsharp;

using Gst;
using Gst.Audio;
using Gst.Base;
using Gst.GObject;
using Gst.Interop;
using Gst.Video;
using Xunit;
using Xunit.Abstractions;

namespace GstSharp.IntegrationTests;

/// <summary>
/// The generated subclassing surface of the parser and the four codec base
/// classes: a parser that cuts its input into fixed size frames, an encoder
/// and a decoder per medium, what <c>pre_push</c> does with the buffer it is
/// lent, and the borrow of a boxed value that a trampoline scopes to the call.
/// </summary>
[Collection(GstCollection.Name)]
public sealed unsafe class SubclassCodecTests
{
    private static readonly TimeSpan BusTimeout = TimeSpan.FromSeconds(20);

    private readonly ITestOutputHelper _output;

    /// <summary>Initialises one test.</summary>
    /// <param name="output">The output of the test.</param>
    public SubclassCodecTests(ITestOutputHelper output) => _output = output;

    /// <summary>
    /// A managed parser frames what a bounded test source produces: it asks
    /// for more data while it has less than a frame, then writes the buffer it
    /// built and the clip flag through the borrowed frame and finishes it, and
    /// what it finished reaches the sink.
    /// </summary>
    [Fact]
    public void AManagedParserFramesWhatItIsGiven()
    {
        using Pipeline pipeline = Pipeline.New("managed-parser");
        using ProbeParse parser = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "parser-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        // The trap is watched across the transition to NULL: stop fires on the
        // way there, and a chain-up that threw would be reported here rather
        // than failing the stream.
        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        // The lifecycle slots are empty below the parser, and the chain-ups
        // answer what GstBaseParse reads an empty one as.
        parser.ChainUpAnswers.AssertAnswered("start", true);
        parser.ChainUpAnswers.AssertAnswered("set_sink_caps", true);
        parser.ChainUpAnswers.AssertAnswered("stop", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed parser: framed={parser.Framed}, fed back={parser.FedBack}, ")
            + FormattableString.Invariant($"rendered={sink.Rendered}, bytes={sink.Bytes}"));

        Assert.True(parser.EveryFrameCarriedABuffer);

        // A frame is larger than one buffer of the source, so the override was
        // called at least once with too little data and wrote a skip size of
        // zero rather than finishing anything.
        Assert.True(parser.FedBack > 0);
        Assert.True(parser.Framed > 0);

        // Everything it finished is what the sink saw, and it saw the buffers
        // the override built rather than the ones the source produced.
        Assert.Equal(parser.Framed, sink.Rendered);
        Assert.Equal((long)parser.Framed * ProbeParse.FrameSize, sink.Bytes);

        // The sink events of the parser were adopted and chained up, so the
        // base class still got the ones it needs.
        Assert.Contains(EventType.StreamStart, parser.Events);
        Assert.Contains(EventType.Caps, parser.Events);
        Assert.Contains(EventType.Segment, parser.Events);
    }

    /// <summary>
    /// A managed parser that answers a negative skip size is refused by the
    /// trampoline: the exception is reported through the trap, the skip size
    /// stays at the zero the base class preset and the slot answers
    /// <see cref="FlowReturn.Error"/> whatever the override answered, so the
    /// stream fails with an error rather than spinning (before 1.28.9, and on
    /// 1.29.1 and 1.29.2) or asserting (from 1.28.9 on otherwise).
    /// </summary>
    /// <param name="answer">The flow return the override answers beside the negative skip size.</param>
    [Theory]
    [InlineData(FlowReturn.Ok)]
    [InlineData(FlowReturn.Error)]
    public void ANegativeSkipSizeIsRefusedAndFailsTheStream(FlowReturn answer)
    {
        const string Refusal = "OnHandleFrame answered a negative skipsize, which handle_frame does not allow.";

        using Pipeline pipeline = Pipeline.New("negative-skip-parser");
        using ProbeNegativeSkipParse parser = new() { Answer = answer };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "negative-skip-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        List<Exception> reported = [];
        void OnReported(Exception exception)
        {
            lock (reported)
            {
                reported.Add(exception);
            }
        }

        ExceptionTrap.UnhandledException += OnReported;
        try
        {
            Bus bus = pipeline.GetBus();
            Assert.NotEqual(StateChangeReturn.Failure, pipeline.SetState(State.Playing));

            // Error only: the order in which the source posts the error and
            // sends EOS is not part of the contract. Were the guard lost, the
            // Error row would fail by assertion (no refusal reported), while
            // the Ok row would re-enter the slot for ever on 1.28.8 and
            // earlier and on 1.29.1 and 1.29.2 (and abort on 1.28.9 and
            // later), which the CI's blame-hang timeout turns into a red run
            // rather than this wait.
            using (Message? message = BusPump.WaitFor(bus, MessageType.Error, BusTimeout))
            {
                Assert.NotNull(message);
            }

            // The drain the EOS after the flow error triggers calls the slot
            // again on the streaming thread; NULL joins it before anything is
            // read below.
            _ = pipeline.SetState(State.Null);
        }
        finally
        {
            _ = pipeline.SetState(State.Null);
            ExceptionTrap.UnhandledException -= OnReported;
        }

        int calls = parser.Calls;
        int refusals;
        lock (reported)
        {
            // The trap is process wide, so only the refusals of this parser
            // are counted.
            refusals = reported.Count(static exception =>
                exception is InvalidOperationException
                && string.Equals(exception.Message, Refusal, StringComparison.Ordinal));
        }

        _output.WriteLine(
            FormattableString.Invariant($"negative skip ({answer}): calls={calls}, refusals={refusals}, ")
            + FormattableString.Invariant($"rendered={sink.Rendered}"));

        // Bounded: the base class left its loop on the flow error instead of
        // calling the slot again for ever.
        Assert.InRange(calls, 1, 8);

        // Every call was refused exactly once.
        Assert.Equal(calls, refusals);
        Assert.Equal(0, sink.Rendered);
    }

    /// <summary>
    /// A managed parser that finishes a frame and answers a positive skip size
    /// in the same call is refused by the trampoline: the base class asserts on
    /// that pair (<c>gstbaseparse.c:2335</c>), so the exception is reported
    /// through the trap, the skip size stays at the zero the base class preset
    /// and the slot answers <see cref="FlowReturn.Error"/> whatever the override
    /// answered, and the stream fails with an error rather than aborting the
    /// process.
    /// </summary>
    /// <param name="answer">The flow return the override answers beside the skip size.</param>
    [Theory]
    [InlineData(FlowReturn.Ok)]
    [InlineData(FlowReturn.Error)]
    public void ASkipAfterAFinishedFrameIsRefusedAndFailsTheStream(FlowReturn answer)
    {
        const string Refusal =
            "OnHandleFrame answered a positive skipsize after FinishFrame consumed input, which handle_frame does not allow.";

        using Pipeline pipeline = Pipeline.New("skip-after-finish-parser");
        using ProbeSkipAfterFinishParse parser = new() { Answer = answer };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "skip-after-finish-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        List<Exception> reported = [];
        void OnReported(Exception exception)
        {
            lock (reported)
            {
                reported.Add(exception);
            }
        }

        ExceptionTrap.UnhandledException += OnReported;
        try
        {
            Bus bus = pipeline.GetBus();
            Assert.NotEqual(StateChangeReturn.Failure, pipeline.SetState(State.Playing));

            // Error only, as for the negative skip size. Were the guard lost,
            // the base class would assert on the pair and abort the test host
            // on every assert-enabled version.
            using (Message? message = BusPump.WaitFor(bus, MessageType.Error, BusTimeout))
            {
                Assert.NotNull(message);
            }

            // The drain the EOS after the flow error triggers calls the slot
            // again on the streaming thread; NULL joins it before anything is
            // read below.
            _ = pipeline.SetState(State.Null);
        }
        finally
        {
            _ = pipeline.SetState(State.Null);
            ExceptionTrap.UnhandledException -= OnReported;
        }

        int calls = parser.Calls;
        int conflicts = parser.Conflicts;
        int refusals;
        lock (reported)
        {
            // The trap is process wide, so only the refusals of this parser
            // are counted.
            refusals = reported.Count(static exception =>
                exception is InvalidOperationException
                && string.Equals(exception.Message, Refusal, StringComparison.Ordinal));
        }

        // Logged, not asserted: unlike the negative skip size, the frame the
        // refused call finished is already downstream when the refusal happens.
        _output.WriteLine(
            FormattableString.Invariant($"skip after finish ({answer}): calls={calls}, conflicts={conflicts}, ")
            + FormattableString.Invariant($"refusals={refusals}, rendered={sink.Rendered}"));

        // Bounded: the base class left its loop on the flow error.
        Assert.InRange(calls, 1, 8);
        Assert.True(conflicts >= 1);

        // Every call that finished and skipped was refused exactly once.
        Assert.Equal(conflicts, refusals);
    }

    /// <summary>
    /// Finishing a frame with a skip size of zero and answering the skip on its
    /// own in the next call is what the base class allows, and the binding lets
    /// it through: the flag a finished frame sets is cleared when the next call
    /// begins, so the skip that follows a finished frame is not refused.
    /// </summary>
    [Fact]
    public void SkippingAndFinishingInSeparateCallsStillWorks()
    {
        using Pipeline pipeline = Pipeline.New("skip-and-finish-parser");
        using ProbeSkipAfterFinishParse parser = new() { Alternate = true };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "skip-and-finish-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        // Reaching EOS without a bus error and with nothing reported through
        // the trap covers both refusal messages.
        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        _output.WriteLine(
            FormattableString.Invariant($"skip and finish: calls={parser.Calls}, finished={parser.Finished}, ")
            + FormattableString.Invariant($"skips={parser.Skips}, rendered={sink.Rendered}"));

        Assert.True(parser.Finished >= 2);
        Assert.True(parser.Skips >= 1);
        Assert.True(sink.Rendered >= 1);
    }

    /// <summary>
    /// The helper the trampoline of <c>handle_frame</c> calls on every exit
    /// leaves a frame that has a buffer alone, and gives one without a buffer
    /// an empty buffer only before GStreamer 1.28.9 and on the 1.29.1 and
    /// 1.29.2 development releases, where the base class reads the field
    /// without a NULL test (<c>gstbaseparse.c:2393</c> at 1.28.6, <c>:2390</c>
    /// at 1.29.2; <c>:2397</c> at 1.28.9 tests for one).
    /// </summary>
    [Fact]
    public void AFrameWithoutABufferIsGivenAnEmptyOneBeforeTheBaseClassReadsIt()
    {
        LogNativeVersion();

        using Gst.Buffer data = Gst.Buffer.NewAllocate(null, 16, null)!;
        using BaseParseFrame frame = BaseParseFrame.New(data, 0, 0);

        // A frame that has a buffer keeps the one it has, on every version.
        BaseParse.RestoreFrameBuffer(frame.Handle);
        using (Gst.Buffer? kept = frame.GetBuffer())
        {
            Assert.NotNull(kept);
            Assert.Equal(data.Handle, kept.Handle);
        }

        frame.SetBuffer(null);
        bool expected = BaseParse.NullFrameBuffer.ComputeIsRead(gstsharp::GstSharp.NativeVersion);
        BaseParse.RestoreFrameBuffer(frame.Handle);

        using Gst.Buffer? after = frame.GetBuffer();
        if (expected)
        {
            Assert.NotNull(after);
            Assert.Equal(0u, after.GetSize());
            Assert.False(after.HasFlags(BufferFlags.Discont));
        }
        else
        {
            Assert.Null(after);
        }

        BaseParse.RestoreFrameBuffer(nint.Zero);

        // The owned frame releases the stored buffer when it is disposed
        // (gst_base_parse_frame_free).
    }

    /// <summary>
    /// The version gate of that fix-up, on fixed versions: every release
    /// before 1.28.9 and the 1.29 development releases up to 1.29.2 read the
    /// buffer without a NULL test; 1.28.9 and later 1.28 releases, 1.29.3 and
    /// later, and 1.30 test for one.
    /// </summary>
    [Theory]
    [InlineData(1u, 24u, 2u, true)]
    [InlineData(1u, 26u, 11u, true)]
    [InlineData(1u, 28u, 8u, true)]
    [InlineData(1u, 29u, 0u, true)]
    [InlineData(1u, 29u, 2u, true)]
    [InlineData(1u, 28u, 9u, false)]
    [InlineData(1u, 28u, 10u, false)]
    [InlineData(1u, 29u, 3u, false)]
    [InlineData(1u, 30u, 0u, false)]
    public void TheEmptyBufferFixUpAppliesExactlyToTheVersionsWithoutTheNullTest(
        uint major, uint minor, uint micro, bool isRead)
    {
        Assert.Equal(isRead, BaseParse.NullFrameBuffer.ComputeIsRead(new Gst.Version(major, minor, micro, 0)));
    }

    /// <summary>
    /// A managed parser that leaves the frame it was handed without a buffer
    /// and answers a skip size of zero with nothing consumed is read as asking
    /// for more data, on every version: from 1.28.9 the base class tests the
    /// buffer for NULL, and before it and on the 1.29.1 and 1.29.2 development
    /// releases the binding put an empty one there rather than let the base
    /// class read the missing one (<c>gstbaseparse.c:2393</c> at 1.28.6). The stream goes on afterwards.
    /// </summary>
    /// <param name="route">How the parser leaves the frame without a buffer, a <see cref="ProbeEmptiedFrameParse.Route"/> name.</param>
    [Theory]
    [InlineData(nameof(ProbeEmptiedFrameParse.Route.FinishZero))]
    [InlineData(nameof(ProbeEmptiedFrameParse.Route.DropZero))]
    [InlineData(nameof(ProbeEmptiedFrameParse.Route.PushHanded))]
    [InlineData(nameof(ProbeEmptiedFrameParse.Route.ClearBuffer))]
    public void AFrameLeftWithoutABufferAsksForMoreData(string route)
    {
        LogNativeVersion();

        ProbeEmptiedFrameParse.Route emptyBy = Enum.Parse<ProbeEmptiedFrameParse.Route>(route);
        using Pipeline pipeline = Pipeline.New("emptied-frame-parser");
        using ProbeEmptiedFrameParse parser = new()
        {
            EmptyBy = emptyBy,
            Afterwards = ProbeEmptiedFrameParse.Then.AnswerZero,
        };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "emptied-frame-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        _output.WriteLine(
            FormattableString.Invariant($"emptied frame ({route}): calls={parser.Calls}, emptied={parser.Emptied}, ")
            + FormattableString.Invariant($"finished={parser.Finished}, rendered={sink.Rendered}"));

        Assert.Equal(ProbeEmptiedFrameParse.Limit, parser.Emptied);

        // The stream went on after the empty rounds.
        Assert.True(parser.Finished >= 1);
        Assert.True(sink.Rendered >= 1);
    }

    /// <summary>
    /// A managed parser that finishes the frame it was handed with a size of
    /// zero and then throws or answers a negative skip size fails the stream:
    /// the skip size stays at zero, which before GStreamer 1.28.9 and on the
    /// 1.29.1 and 1.29.2 development releases made the base class read the
    /// buffer the finished frame no longer has; on those versions the binding
    /// puts an empty one there on every exit of the trampoline, the exception
    /// one included.
    /// </summary>
    /// <param name="then">What the parser does once it finished the frame, a <see cref="ProbeEmptiedFrameParse.Then"/> name.</param>
    [Theory]
    [InlineData(nameof(ProbeEmptiedFrameParse.Then.Throw))]
    [InlineData(nameof(ProbeEmptiedFrameParse.Then.NegativeSkip))]
    public void AFailureAfterAZeroSizedFinishFailsTheStreamInsteadOfCrashing(string then)
    {
        const string NegativeSkipRefusal =
            "OnHandleFrame answered a negative skipsize, which handle_frame does not allow.";

        LogNativeVersion();

        ProbeEmptiedFrameParse.Then afterwards = Enum.Parse<ProbeEmptiedFrameParse.Then>(then);
        string expectedMessage = afterwards == ProbeEmptiedFrameParse.Then.Throw
            ? ProbeEmptiedFrameParse.ThrownMessage
            : NegativeSkipRefusal;

        using Pipeline pipeline = Pipeline.New("emptied-frame-failure-parser");
        using ProbeEmptiedFrameParse parser = new()
        {
            EmptyBy = ProbeEmptiedFrameParse.Route.FinishZero,
            Afterwards = afterwards,
        };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "emptied-frame-failure-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 40);
        Assert.True(pipeline.AddMany(source, parser, sink));
        Assert.True(source.Link(parser));
        Assert.True(parser.Link(sink));

        List<Exception> reported = [];
        void OnReported(Exception exception)
        {
            lock (reported)
            {
                reported.Add(exception);
            }
        }

        ExceptionTrap.UnhandledException += OnReported;
        try
        {
            Bus bus = pipeline.GetBus();
            Assert.NotEqual(StateChangeReturn.Failure, pipeline.SetState(State.Playing));

            using (Message? message = BusPump.WaitFor(bus, MessageType.Error, BusTimeout))
            {
                Assert.NotNull(message);
            }

            // The drain the EOS after the flow error triggers calls the slot
            // again on the streaming thread; NULL joins it before anything is
            // read below.
            _ = pipeline.SetState(State.Null);
        }
        finally
        {
            _ = pipeline.SetState(State.Null);
            ExceptionTrap.UnhandledException -= OnReported;
        }

        int calls = parser.Calls;
        int emptied = parser.Emptied;
        int failures;
        lock (reported)
        {
            // The trap is process wide, so only the exceptions of this parser
            // are counted.
            failures = reported.Count(exception =>
                exception is InvalidOperationException
                && string.Equals(exception.Message, expectedMessage, StringComparison.Ordinal));
        }

        _output.WriteLine(
            FormattableString.Invariant($"failure after a zero sized finish ({then}): calls={calls}, emptied={emptied}, ")
            + FormattableString.Invariant($"failures={failures}, rendered={sink.Rendered}"));

        // Bounded: the base class left its loop on the flow error.
        Assert.InRange(calls, 1, 8);
        Assert.True(emptied >= 1);

        // Every call that emptied the frame failed exactly once.
        Assert.Equal(emptied, failures);
    }

    /// <summary>
    /// A managed audio encoder is given a valid audio info to negotiate with,
    /// answers one buffer per block of samples, and is asked for a drain with
    /// no buffer when the stream ends.
    /// </summary>
    [Fact]
    public void AManagedAudioEncoderAnswersOneBufferPerBlock()
    {
        using Pipeline pipeline = Pipeline.New("managed-audio-encoder");
        using ProbeAudioEncoder encoder = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "encoder-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 10);
        Assert.True(pipeline.AddMany(source, encoder, sink));
        Assert.True(source.Link(encoder));
        Assert.True(encoder.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        // set_format is the one slot of the four that is not chained up: the C
        // refuses an empty one with g_return_val_if_fail.
        encoder.ChainUpAnswers.AssertAnswered("open", true);
        encoder.ChainUpAnswers.AssertAnswered("start", true);
        encoder.ChainUpAnswers.AssertAnswered("stop", true);
        encoder.ChainUpAnswers.AssertAnswered("close", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed audio encoder: encoded={encoder.Encoded}, drains={encoder.Drains}, ")
            + FormattableString.Invariant($"rate={encoder.Rate}, channels={encoder.Channels}, rendered={sink.Rendered}"));

        // The info the set_format slot was lent was a real one.
        Assert.True(encoder.Rate > 0);
        Assert.True(encoder.Channels > 0);

        Assert.True(encoder.Encoded > 0);
        Assert.Equal(encoder.Encoded, sink.Rendered);

        // The end of the stream reaches handle_frame as a null buffer.
        Assert.True(encoder.Drains > 0);

        Assert.Contains(EventType.Caps, encoder.Events);
        Assert.Contains(EventType.Eos, encoder.Events);
    }

    /// <summary>
    /// A managed audio decoder treats the raw audio it is fed as the coded
    /// stream: every buffer reaches <c>handle_frame</c>, and the drain at the
    /// end of the stream reaches it as a null buffer.
    /// </summary>
    [Fact]
    public void AManagedAudioDecoderIsDrainedWithANullBuffer()
    {
        using Pipeline pipeline = Pipeline.New("managed-audio-decoder");
        using ProbeAudioDecoder decoder = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "decoder-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 10);
        Assert.True(pipeline.AddMany(source, decoder, sink));
        Assert.True(source.Link(decoder));
        Assert.True(decoder.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        decoder.ChainUpAnswers.AssertAnswered("open", true);
        decoder.ChainUpAnswers.AssertAnswered("start", true);
        decoder.ChainUpAnswers.AssertAnswered("set_format", true);
        decoder.ChainUpAnswers.AssertAnswered("stop", true);
        decoder.ChainUpAnswers.AssertAnswered("close", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed audio decoder: decoded={decoder.Decoded}, drains={decoder.Drains}, ")
            + FormattableString.Invariant($"rendered={sink.Rendered}"));

        Assert.True(decoder.Decoded > 0);
        Assert.True(sink.Rendered > 0);
        Assert.True(decoder.Drains > 0);
    }

    /// <summary>
    /// A managed video encoder adopts every frame it is handed and consumes it
    /// with <c>FinishFrame</c>: the library frees each of them again, which the
    /// notify of the frame's user data reports.
    /// </summary>
    [Fact]
    public void AManagedVideoEncoderConsumesEveryFrameItAdopts()
    {
        const int Frames = 5;

        using Pipeline pipeline = Pipeline.New("managed-video-encoder");
        using ProbeVideoEncoder encoder = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("videotestsrc", "video-encoder-source")
            ?? throw new InvalidOperationException("videotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", Frames);
        Assert.True(pipeline.AddMany(source, encoder, sink));
        Assert.True(source.Link(encoder));
        Assert.True(encoder.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        encoder.ChainUpAnswers.AssertAnswered("open", true);
        encoder.ChainUpAnswers.AssertAnswered("start", true);
        encoder.ChainUpAnswers.AssertAnswered("set_format", true);
        encoder.ChainUpAnswers.AssertAnswered("pre_push", FlowReturn.Ok);
        encoder.ChainUpAnswers.AssertAnswered("finish", FlowReturn.Ok);
        encoder.ChainUpAnswers.AssertAnswered("stop", true);
        encoder.ChainUpAnswers.AssertAnswered("close", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed video encoder: encoded={encoder.Encoded}, released={encoder.Released}, ")
            + FormattableString.Invariant($"width={encoder.Width}, rendered={sink.Rendered}"));

        Assert.Equal(Frames, encoder.Encoded);
        Assert.Equal(Frames, sink.Rendered);
        Assert.True(encoder.Width > 0);

        // Nothing is left holding a frame: every one of them was freed.
        Assert.Equal(Frames, encoder.Released);
    }

    /// <summary>
    /// The same for a managed video decoder, which allocates the output buffer
    /// of the frame it adopted before finishing it.
    /// </summary>
    [Fact]
    public void AManagedVideoDecoderConsumesEveryFrameItAdopts()
    {
        const int Frames = 5;

        using Pipeline pipeline = Pipeline.New("managed-video-decoder");
        using ProbeVideoDecoder decoder = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("videotestsrc", "video-decoder-source")
            ?? throw new InvalidOperationException("videotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", Frames);
        Assert.True(pipeline.AddMany(source, decoder, sink));
        Assert.True(source.Link(decoder));
        Assert.True(decoder.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        decoder.ChainUpAnswers.AssertAnswered("open", true);
        decoder.ChainUpAnswers.AssertAnswered("start", true);
        decoder.ChainUpAnswers.AssertAnswered("set_format", true);
        decoder.ChainUpAnswers.AssertAnswered("finish", FlowReturn.Ok);
        decoder.ChainUpAnswers.AssertAnswered("stop", true);
        decoder.ChainUpAnswers.AssertAnswered("close", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed video decoder: decoded={decoder.Decoded}, released={decoder.Released}, ")
            + FormattableString.Invariant($"rendered={sink.Rendered}"));

        Assert.Equal(Frames, decoder.Decoded);
        Assert.Equal(Frames, sink.Rendered);
        Assert.Equal(Frames, decoder.Released);

        Assert.Contains(EventType.Caps, decoder.Events);
        Assert.Contains(EventType.Eos, decoder.Events);
    }

    /// <summary>
    /// A <c>pre_push</c> override that hands the very buffer back costs no
    /// reference: the slot answers the buffer its caller lent it, and the one
    /// reference that came in is the one that goes out.
    /// </summary>
    [Fact]
    public void ThePrePushOverrideThatAnswersItsOwnBufferMintsNoReference()
    {
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.Unchanged };

        nint mine = TestNatives.BufferNewAllocate(nint.Zero, 4, nint.Zero);
        _ = TestNatives.MiniObjectRef(mine);
        Assert.Equal(2, Refcount(mine));

        nint buf = mine;
        FlowReturn flow = CallPrePush(encoder, &buf);

        _output.WriteLine(FormattableString.Invariant(
            $"pre_push identity: flow={flow}, lent=0x{mine:x}, answered=0x{buf:x}, refcount={Refcount(mine)}"));

        Assert.Equal(FlowReturn.Ok, flow);
        Assert.Equal(mine, buf);

        // The reference the slot was handed is the one it hands back.
        Assert.Equal(2, Refcount(mine));

        TestNatives.MiniObjectUnref(mine);
        TestNatives.MiniObjectUnref(mine);
    }

    /// <summary>
    /// A <c>pre_push</c> override that chains up hands the buffer on unchanged:
    /// the parent slot of a direct subclass is NULL, so the chain-up answers
    /// <see cref="FlowReturn.Ok"/> before it hands anything over, the wrapper
    /// stays attached, and the reference the slot was lent is the one it
    /// answers with.
    /// </summary>
    [Fact]
    public void ThePrePushOverrideThatChainsUpHandsTheBufferOn()
    {
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.ChainUp };

        nint mine = TestNatives.BufferNewAllocate(nint.Zero, 4, nint.Zero);
        _ = TestNatives.MiniObjectRef(mine);
        Assert.Equal(2, Refcount(mine));

        nint buf = mine;
        FlowReturn flow = CallPrePush(encoder, &buf);

        _output.WriteLine(FormattableString.Invariant(
            $"pre_push chain-up: flow={flow}, lent=0x{mine:x}, answered=0x{buf:x}, refcount={Refcount(mine)}"));

        // The NULL parent slot is answered for, and nothing was consumed.
        Assert.Equal(FlowReturn.Ok, flow);
        Assert.Equal(mine, buf);
        Assert.Equal(2, Refcount(mine));

        TestNatives.MiniObjectUnref(mine);
        TestNatives.MiniObjectUnref(mine);
    }

    /// <summary>
    /// The same chain-up inside a running pipeline: every buffer the encoder
    /// hands to <c>pre_push</c> and chains up with still reaches the sink.
    /// </summary>
    [Fact]
    public void AManagedAudioEncoderThatChainsUpPrePushStillPushesEveryBuffer()
    {
        using Pipeline pipeline = Pipeline.New("managed-audio-encoder-chain-up");
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.ChainUp };
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "chain-up-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 10);
        Assert.True(pipeline.AddMany(source, encoder, sink));
        Assert.True(source.Link(encoder));
        Assert.True(encoder.Link(sink));

        BusPump.RunToEos(pipeline, BusTimeout, _output);

        _output.WriteLine(FormattableString.Invariant(
            $"pre_push chain-up pipeline: encoded={encoder.Encoded}, rendered={sink.Rendered}"));

        Assert.True(encoder.Encoded > 0);
        Assert.Equal(encoder.Encoded, sink.Rendered);
    }

    /// <summary>
    /// A <c>pre_push</c> override that answers a buffer of its own releases the
    /// one it was lent: the third form takes the reference in and hands another
    /// one out.
    /// </summary>
    [Fact]
    public void ThePrePushOverrideThatReplacesTheBufferReleasesTheLentOne()
    {
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.Replace };

        nint mine = TestNatives.BufferNewAllocate(nint.Zero, 4, nint.Zero);
        _ = TestNatives.MiniObjectRef(mine);

        nint buf = mine;
        FlowReturn flow = CallPrePush(encoder, &buf);

        _output.WriteLine(
            FormattableString.Invariant($"pre_push replace: flow={flow}, lent=0x{mine:x} refcount={Refcount(mine)}, ")
            + FormattableString.Invariant($"answered=0x{buf:x} refcount={Refcount(buf)}"));

        Assert.Equal(FlowReturn.Ok, flow);
        Assert.NotEqual(mine, buf);
        Assert.NotEqual(nint.Zero, buf);

        // The lent buffer lost the reference the slot was handed, and the
        // answer carries exactly one.
        Assert.Equal(1, Refcount(mine));
        Assert.Equal(1, Refcount(buf));

        TestNatives.MiniObjectUnref(buf);
        TestNatives.MiniObjectUnref(mine);
    }

    /// <summary>
    /// A <c>pre_push</c> override that answers no buffer drops it: the handle
    /// is cleared and the reference the slot was handed is released.
    /// </summary>
    [Fact]
    public void ThePrePushOverrideThatAnswersNothingReleasesTheBuffer()
    {
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.NullOut };

        nint mine = TestNatives.BufferNewAllocate(nint.Zero, 4, nint.Zero);
        _ = TestNatives.MiniObjectRef(mine);

        nint buf = mine;
        FlowReturn flow = CallPrePush(encoder, &buf);

        _output.WriteLine(FormattableString.Invariant(
            $"pre_push null: flow={flow}, answered=0x{buf:x}, refcount={Refcount(mine)}"));

        Assert.Equal(FlowReturn.Ok, flow);
        Assert.Equal(nint.Zero, buf);
        Assert.Equal(1, Refcount(mine));

        TestNatives.MiniObjectUnref(mine);
    }

    /// <summary>
    /// A <c>pre_push</c> override that throws is answered for by the trap: the
    /// slot reports an error, the handle is cleared, and the buffer the
    /// override never handed on is released rather than leaked.
    /// </summary>
    [Fact]
    public void ThePrePushOverrideThatThrowsReleasesTheBuffer()
    {
        using ProbeAudioEncoder encoder = new() { PrePush = PrePushBehaviour.Throw };

        List<Exception> trapped = [];
        void OnTrapped(Exception exception) => trapped.Add(exception);

        nint mine = TestNatives.BufferNewAllocate(nint.Zero, 4, nint.Zero);
        _ = TestNatives.MiniObjectRef(mine);

        nint buf = mine;
        FlowReturn flow;

        ExceptionTrap.UnhandledException += OnTrapped;

        try
        {
            flow = CallPrePush(encoder, &buf);
        }
        finally
        {
            ExceptionTrap.UnhandledException -= OnTrapped;
        }

        _output.WriteLine(
            FormattableString.Invariant($"pre_push throw: flow={flow}, answered=0x{buf:x}, refcount={Refcount(mine)}, ")
            + FormattableString.Invariant($"trapped={trapped.Count}"));

        Assert.Equal(FlowReturn.Error, flow);
        Assert.Equal(nint.Zero, buf);
        Assert.Equal(1, Refcount(mine));
        Assert.Contains(trapped, exception => exception is InvalidOperationException);

        TestNatives.MiniObjectUnref(mine);
    }

    /// <summary>
    /// <c>AudioFilter::setup</c> is bound: a managed audio filter is lent the
    /// negotiated audio info, and the wrapper of that info stops meaning
    /// anything the moment the call returns.
    /// </summary>
    [Fact]
    public void AManagedAudioFilterIsLentTheNegotiatedAudioInfo()
    {
        using Pipeline pipeline = Pipeline.New("managed-audio-filter-setup");
        using ProbeAudioFilter filter = new();
        using ProbeAnySink sink = new();
        Element source = ElementFactory.Make("audiotestsrc", "filter-source")
            ?? throw new InvalidOperationException("audiotestsrc is part of the base plugins.");

        source.SetProperty("num-buffers", 5);
        Assert.True(pipeline.AddMany(source, filter, sink));
        Assert.True(source.Link(filter));
        Assert.True(filter.Link(sink));

        TrapWatch.NothingIsReported(() => BusPump.RunToEos(pipeline, BusTimeout, _output));

        filter.ChainUpAnswers.AssertAnswered("setup", true);

        _output.WriteLine(
            FormattableString.Invariant($"managed audio filter: rate={filter.SetupRate}, channels={filter.SetupChannels}, ")
            + FormattableString.Invariant($"transformed={filter.Transformed}"));

        Assert.True(filter.SetupRate > 0);
        Assert.True(filter.SetupChannels > 0);
        Assert.True(filter.Transformed > 0);

        // The borrow is scoped to the call: the wrapper the override kept is
        // detached, so reading through it throws rather than reading memory
        // the library may have reused.
        AudioInfo escaped = Assert.IsType<AudioInfo>(filter.EscapedInfo);
        _ = Assert.Throws<ObjectDisposedException>(() => escaped.Rate);
    }

    /// <summary>
    /// Every one of the five classes calls <c>handle_frame</c> unguarded, so a
    /// registration that leaves it out is refused before the type name is
    /// taken.
    /// </summary>
    [Fact]
    public void ACodecWithoutTheHandleFrameSlotIsRefused()
    {
        AssertRefused(
            "GstSharpTestParseWithoutHandleFrame",
            name => BaseParse.DefineSubclass(name, _ => { }, BaseParse.StartOverride));

        AssertRefused(
            "GstSharpTestAudioDecoderWithoutHandleFrame",
            name => AudioDecoder.DefineSubclass(name, _ => { }, AudioDecoder.StartOverride));

        AssertRefused(
            "GstSharpTestAudioEncoderWithoutHandleFrame",
            name => AudioEncoder.DefineSubclass(name, _ => { }, AudioEncoder.StartOverride));

        AssertRefused(
            "GstSharpTestVideoDecoderWithoutHandleFrame",
            name => VideoDecoder.DefineSubclass(name, _ => { }, VideoDecoder.StartOverride));

        AssertRefused(
            "GstSharpTestVideoEncoderWithoutHandleFrame",
            name => VideoEncoder.DefineSubclass(name, _ => { }, VideoEncoder.StartOverride));
    }

    /// <summary>
    /// An audio encoder is the one codec with a second required slot:
    /// <c>gst_audio_encoder_sink_setcaps</c> refuses an empty
    /// <c>set_format</c> with <c>g_return_val_if_fail</c>
    /// (<c>gstaudioencoder.c:1464</c>), so an encoder without it would register
    /// and then fail every caps event with a critical. The registration says so
    /// instead, before the type name is taken.
    /// </summary>
    /// <remarks>
    /// The message names <c>SetFormatOverride</c> alone: <c>handle_frame</c> is
    /// declared here, and the slots are checked in the order their rule lists
    /// them, so the refusal is about the one that is missing.
    /// </remarks>
    [Fact]
    public void AnAudioEncoderWithoutTheSetFormatSlotIsRefused()
    {
        const string TypeName = "GstSharpTestAudioEncoderWithoutSetFormat";

        Assert.False(GType.FromName(TypeName).IsValid);

        ArgumentException error = Assert.Throws<ArgumentException>(
            () => AudioEncoder.DefineSubclass(TypeName, _ => { }, AudioEncoder.HandleFrameOverride));

        _output.WriteLine(error.Message);
        Assert.Contains("SetFormatOverride", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("HandleFrameOverride", error.Message, StringComparison.Ordinal);
        Assert.False(GType.FromName(TypeName).IsValid);
    }

    private static int Refcount(nint handle) => ((MiniObjectRaw*)handle)->Refcount;

    private static nint ClassOf(Gst.GObject.Object instance) => *(nint*)instance.Handle;

    private static FlowReturn CallPrePush(AudioEncoder encoder, nint* buffer)
    {
        Gst.Audio.AudioEncoderClassRaw* klass = (Gst.Audio.AudioEncoderClassRaw*)ClassOf(encoder);

        Assert.NotEqual(nint.Zero, klass->PrePush);

        return (FlowReturn)((delegate* unmanaged[Cdecl]<nint, nint*, int>)klass->PrePush)(
            encoder.Handle,
            buffer);
    }

    private void AssertRefused(string typeName, Func<string, SubclassType> define)
    {
        Assert.False(GType.FromName(typeName).IsValid);

        ArgumentException error = Assert.Throws<ArgumentException>(() => define(typeName));

        _output.WriteLine(error.Message);
        Assert.Contains("HandleFrameOverride", error.Message, StringComparison.Ordinal);
        Assert.False(GType.FromName(typeName).IsValid);
    }

    private void LogNativeVersion()
    {
        Gst.Version version = gstsharp::GstSharp.NativeVersion;
        _output.WriteLine(FormattableString.Invariant(
            $"native version: {version.Description} ({version.Major}.{version.Minor}.{version.Micro}.{version.Nano})"));
    }
}
