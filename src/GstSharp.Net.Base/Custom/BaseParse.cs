namespace Gst.Base;

/// <summary>
/// The part of <c>GstBaseParse</c> the binding has to know by itself: whether
/// the parser consumed input in the round of frame processing that is running.
/// </summary>
/// <remarks>
/// <c>gst_base_parse_handle_buffer</c> asserts that a subclass does not both
/// finish a frame and answer a skip in one call of <c>handle_frame</c>
/// (<c>gstbaseparse.c:2335</c> at 1.28.6). What it compares is
/// <c>priv-&gt;flushed</c>, a private counter it resets right before the slot
/// (<c>:2317</c>) and <c>gst_base_parse_finish_frame</c> grows
/// (<c>:2785</c> at 1.28.6). The field below has the same three events and nothing
/// else - it is not saved around a nested round, not kept per thread and not
/// cleared when the slot returns - because the counter is not either, and a
/// tidier life cycle would refuse what C accepts or miss what C asserts on.
/// </remarks>
public unsafe partial class BaseParse
{
    private bool _finishedSinceHandleFrame;

    /// <summary>Records a <c>FinishFrame</c> that consumes input; the preconditions overlay calls it.</summary>
    private void NoteFinishFrame(BaseParseFrame frame, int size)
    {
        // Both handles are read first, so a disposed parser or a frame that
        // outlived its call throws before anything is noted: C never sees
        // such a call.
        _ = Handle;
        nint raw = frame.Handle;

        // gst_base_parse_finish_frame returns before it counts when the frame
        // has no buffer (gstbaseparse.c:2771 at 1.28.6) and adds nothing for a
        // size of zero or below (:2772-2774, :2785). The one check that cannot be
        // repeated here reads the private adapter (:2773): a size above what
        // the parser holds is noted although C refuses it with a critical.
        if (size > 0 && ((BaseParseFrameRaw*)raw)->Buffer != nint.Zero)
        {
            _finishedSinceHandleFrame = true;
        }

        GC.KeepAlive(frame);
    }

    /// <summary>Starts a round the way <c>gstbaseparse.c:2317</c> (1.28.6) does; the trampoline of <c>handle_frame</c> calls it.</summary>
    private void ResetFinishedFrames() => _finishedSinceHandleFrame = false;

    /// <summary>Refuses the pair <c>gstbaseparse.c:2335</c> (1.28.6) asserts on.</summary>
    private void ThrowIfSkipFollowsFinish(int skipsize)
    {
        if (skipsize > 0 && _finishedSinceHandleFrame)
        {
            throw new InvalidOperationException(
                "OnHandleFrame answered a positive skipsize after FinishFrame consumed input, which handle_frame does not allow.");
        }
    }
}
