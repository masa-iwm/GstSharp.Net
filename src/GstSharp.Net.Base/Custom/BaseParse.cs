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

    /// <summary>
    /// Puts an empty buffer into a frame that has none, on the versions whose
    /// base class reads the field without looking; the trampoline of
    /// <c>handle_frame</c> calls it from its <c>finally</c> block.
    /// </summary>
    /// <param name="frame">The raw frame <c>handle_frame</c> was handed, or zero.</param>
    /// <remarks>
    /// Once the slot has returned with nothing skipped and nothing flushed,
    /// <c>gst_base_parse_handle_buffer</c> reads the DISCONT flag off
    /// <c>frame-&gt;buffer</c>: unguarded at <c>gstbaseparse.c:2332</c> (1.24.2)
    /// and <c>:2393</c> (1.28.6), behind a NULL test from 1.28.9 on
    /// (<c>:2397</c> at 1.28.9). The 1.29.1 and 1.29.2 development releases
    /// predate that fix and still read it unguarded (<c>:2390</c>), so the
    /// fix-up applies before 1.28.9 and on 1.29.0 through 1.29.2 (1.29.0: git
    /// builds only). The field
    /// is NULL whenever the frame was pushed or dropped (<c>:2624-2627</c>,
    /// <c>:2824</c> at 1.28.6). An empty buffer carries no DISCONT flag and
    /// is released by the <c>gst_base_parse_frame_free</c> that follows
    /// (<c>:2397</c> at 1.28.6, <c>:767-769</c>); nothing else reads the
    /// field in between. Nothing is
    /// predicted: a frame whose input was consumed gets the buffer too and
    /// only has it released again, and the skip size is not consulted,
    /// because C rewrites a positive one to zero when the adapter is empty
    /// (<c>:2373</c>). The method must not throw, being called from a
    /// <c>finally</c>: it reads one static and one field, and calls a
    /// function every GStreamer 1.x exports.
    /// </remarks>
    internal static void RestoreFrameBuffer(nint frame)
    {
        if (frame == nint.Zero || !NullFrameBuffer.IsRead)
        {
            return;
        }

        BaseParseFrameRaw* raw = (BaseParseFrameRaw*)frame;
        if (raw->Buffer == nint.Zero)
        {
            raw->Buffer = Gst.GstNative.BufferNew();
        }
    }

    /// <summary>
    /// Whether the loaded GStreamer lacks the NULL test of 1.28.9: any version
    /// before 1.28.9, and the 1.29.1 and 1.29.2 development releases.
    /// </summary>
    internal static class NullFrameBuffer
    {
        // Read on first use, which is inside a slot and so after the native
        // library is loaded; the version is read from the library itself, so
        // it does not depend on GstSharp.Initialize. The 1.26 series never
        // received the fix, so the test is on the full version and not on the
        // minor. Upstream fix 148c092b75 is on main (backported as 991aa3520c,
        // in 1.28.9) and in no 1.29 tag up to 1.29.2.
        internal static readonly bool IsRead = ComputeIsRead(Gst.Version.FromNative());

        // Keeps the type from being initialised ahead of its first use.
        static NullFrameBuffer()
        {
        }

        internal static bool ComputeIsRead(Gst.Version version) =>
            !version.IsAtLeast(1, 28, 9) || (version.Major == 1 && version.Minor == 29 && version.Micro <= 2);
    }
}
