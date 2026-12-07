using GstSharp.Generator.GirParsing.Model;

namespace GstSharp.Generator.Planning;

/// <summary>
/// How the trampoline of a virtual method projects one argument it is handed,
/// and how the chain-up helper hands it back to the parent slot.
/// </summary>
/// <remarks>
/// The buckets are the ones <c>docs/subclassing.md</c> §4.3 names, decided
/// once by the planner so that the emitter never re-derives them from the gir.
/// </remarks>
internal enum VfuncBucket
{
    /// <summary>A blittable value, an enumeration or a string: a cast either way.</summary>
    Cast,

    /// <summary>A GObject the call lends, wrapped with <c>Transfer.None</c>.</summary>
    BorrowGObject,

    /// <summary>
    /// An instance of the same managed type the slot's own instance has, handed
    /// to the slot by the base class that just created it and may still hold it
    /// floating. It is resolved the way the instance is - interned wrapper or
    /// fabricated one, no reference sunk - so the reference the caller still
    /// means to drop stays its own.
    /// </summary>
    SiblingGObject,

    /// <summary>
    /// A mini object the call lends, wrapped by a true borrow that takes no
    /// reference (<c>Gst.Interop.Borrowed</c>), because an override may have to
    /// write to what it was given.
    /// </summary>
    BorrowMiniObject,

    /// <summary>A boxed or opaque record the call lends, wrapped with <c>Transfer.None</c>.</summary>
    BorrowWrapper,

    /// <summary>
    /// A boxed value the call lends, wrapped by a true borrow that takes no
    /// copy (<c>Gst.Interop.Borrowed</c>), because the caller of the slot reads
    /// back what the override wrote. The wrapper is invalidated when the call
    /// returns, so nothing managed can reach the value afterwards.
    /// </summary>
    BorrowBoxed,

    /// <summary>
    /// An opaque record the call lends, whose wrapper is a bare pointer holder
    /// and therefore takes no part in the ownership of what it points at. The
    /// pointer is usually a stack address of the caller, so the wrapper is only
    /// meaningful while the call runs.
    /// </summary>
    BorrowOpaque,

    /// <summary>
    /// A handle the call gives up: the trampoline adopts it with
    /// <c>Transfer.Full</c> and the chain-up hands the parent slot a value
    /// minted for it.
    /// </summary>
    Adopt,

    /// <summary>A blittable value, an enumeration or a wrapper the call produces.</summary>
    OutScalar,

    /// <summary>A handle the call produces, whose reference the caller takes over.</summary>
    OutHandle,

    /// <summary>
    /// A handle the call is given and may replace. The value on entry is
    /// borrowed and the value on exit is written back.
    /// </summary>
    InOutHandle,

    /// <summary>
    /// A handle the caller gives up on entry and takes back on exit: the
    /// trampoline adopts what it is handed, and hands whatever the override
    /// left behind back without a reference of its own. An override that
    /// replaced the value leaves the wrapper of the value on entry to be
    /// disposed by the trampoline.
    /// </summary>
    InOutHandOver,

    /// <summary>
    /// A block of elements the call is given as a pointer with a count beside
    /// it, projected onto one span. The memory belongs to the caller for the
    /// duration of the call and to nobody afterwards.
    /// </summary>
    Span,

    /// <summary>
    /// The parameter that counts the elements of a <see cref="Span"/>. It is
    /// part of the slot and not of the managed member, whose span carries the
    /// count in its length.
    /// </summary>
    SpanCount,

    /// <summary>
    /// The parameter a slot writes the length of the block it answers into. It
    /// is hidden from the managed override for the same reason
    /// <see cref="SpanCount"/> is — the array carries its own length — and it
    /// is zeroed before anything else happens, so that every failure path of
    /// the trampoline leaves the NULL block and the count of zero the caller
    /// of the slot reads as "no elements".
    /// </summary>
    AnsweredCount,

    /// <summary>
    /// A parameter specification the slot is lent, wrapped for the duration of
    /// the call. The wrapper takes a reference of its own — the constructor of
    /// a <c>ParamSpec</c> sinks what it is handed — and is disposed when the
    /// override returns, which is the only leak free shape: the wrapper has no
    /// finalizer to give that reference back later.
    /// </summary>
    BorrowParamSpec,

    /// <summary>
    /// A <c>GValue</c> the slot is handed, projected onto the read only
    /// <c>Gst.GObject.ValueView</c>. Nothing is allocated and nothing is
    /// released: the storage belongs to the caller of the slot, and the view is
    /// a <c>ref struct</c> the compiler keeps from outliving the call.
    /// </summary>
    BorrowValueView,
}

/// <summary>
/// What the trampoline does with the value the managed override returned.
/// </summary>
internal enum VfuncReturnBucket
{
    /// <summary>Nothing; the slot is <c>void</c>.</summary>
    Void,

    /// <summary>A blittable value, an enumeration or a string: a cast.</summary>
    Cast,

    /// <summary>A GObject the caller takes over, which is referenced once more on the way out.</summary>
    OwnedGObject,

    /// <summary>A mini object the caller takes over, which is referenced once more on the way out.</summary>
    OwnedMiniObject,

    /// <summary>
    /// A handle the caller only borrows, whose reference stays with the
    /// wrapper the override answered.
    /// </summary>
    BorrowedHandle,

    /// <summary>
    /// A GObject the caller receives one new <em>floating</em> reference of:
    /// the trampoline references the handle once more and forces the floating
    /// flag back on, so the wrapper keeps the reference it owns and the caller
    /// owns the one it was handed. It may sink that reference - a bin does - or
    /// drop it with a bare unref, which is what gst-device-monitor.c:200,205
    /// does, and neither touches the wrapper.
    /// </summary>
    /// <remarks>
    /// No gir transfer kind spells this, so the bucket is chosen by the overlay
    /// key <c>vfuncFloatingReturns</c> alone. gst_device_create_element hands
    /// the answer of its slot on exactly as it came and raises a g_critical
    /// when it is not floating (gstdevice.c:206-226), so neither of the two
    /// buckets the transfer would select is right: a borrow leaves the caller
    /// with a pointer it owns no reference of, and an owned answer leaks the
    /// second reference on the path where the caller sinks.
    /// </remarks>
    FloatingGObject,

    /// <summary>
    /// A counted block of parameter specifications the caller takes over: the
    /// trampoline allocates the block, references every element into it and
    /// writes the count beside it. The wrappers the override answered are
    /// consumed — disposed once their reference has been taken — because a
    /// <c>ParamSpec</c> wrapper has no finalizer and the override handed them
    /// over. An answer of nothing is the NULL block and the count of zero,
    /// which is what the C default answers for an element with no children.
    /// </summary>
    ParamSpecArray,
}

/// <summary>One argument of a virtual method.</summary>
/// <param name="Argument">The marshalling of the argument.</param>
/// <param name="Bucket">What the trampoline and the chain-up do with it.</param>
/// <param name="IsIdentity">
/// Whether the caller of the slot compares the handle it gets back with one it
/// already holds and only releases the input when the two differ, which makes a
/// reference taken on an unchanged answer a leak. Named by the overlay key
/// <c>vfuncIdentityBuffers</c>.
/// </param>
/// <param name="IdentityReference">
/// The raw parameter whose handle an identity preserving <em>out</em> argument
/// is compared with, or <see langword="null"/> when the comparison is against
/// the value the pointer held on entry, which is what an <em>inout</em>
/// argument compares with.
/// </param>
/// <param name="CountOf">
/// The span whose elements a <see cref="VfuncBucket.SpanCount"/> argument
/// counts, or <see langword="null"/> when the argument counts nothing.
/// </param>
/// <param name="IsOptional">
/// Whether the caller of the slot may pass no storage at all, which the gir
/// spells <c>optional="1"</c> on a produced argument. A slot that writes
/// through such a pointer without looking at it crashes the process the first
/// time somebody asks for less than the slot produces.
/// </param>
/// <param name="IsBoxed">
/// Whether the handle is a boxed value rather than a mini object or a GObject,
/// which decides how a lent one is wrapped and how an owned one is handed on:
/// a boxed value is copied and freed through its <c>GType</c> instead of
/// through a reference count of its own.
/// </param>
/// <param name="NonNegative">
/// Whether the argument is a gint or gint64 out whose caller takes no negative
/// value, which the trampoline refuses before it stores it. Named by the
/// overlay key <c>vfuncNonNegativeOuts</c>.
/// </param>
internal sealed record VfuncArgument(
    ArgumentPlan Argument,
    VfuncBucket Bucket,
    bool IsIdentity = false,
    string? IdentityReference = null,
    string? CountOf = null,
    bool IsOptional = false,
    bool IsBoxed = false,
    bool NonNegative = false);

/// <summary>
/// Everything the emitter needs to write one <c>&lt;virtual-method&gt;</c>: the
/// managed <c>OnX</c> member, the chain-up helpers and the trampoline the class
/// struct slot is set to.
/// </summary>
/// <remarks>
/// A virtual method crosses the boundary in both directions. Native code calls
/// into managed code through the trampoline, which is the direction a signal
/// handler is planned in; and the chain-up calls back out through the slot of
/// the parent class, which is the direction a method is planned in. The plan
/// therefore carries one bucket per argument that both renderings read.
/// </remarks>
internal sealed class VirtualMethodPlan
{
    /// <summary>Gets the gir declaration.</summary>
    internal required GirVirtualMethod Method { get; init; }

    /// <summary>Gets the key the overlays address the slot by, as <c>Gst.Element::change_state</c>.</summary>
    internal required string OverlayKey { get; init; }

    /// <summary>Gets the C# name of the slot, as <c>ChangeState</c>.</summary>
    internal required string Name { get; init; }

    /// <summary>Gets the name of the mirror field the slot lives in.</summary>
    internal required string SlotMember { get; init; }

    /// <summary>Gets the C# name the raw instance pointer carries in the generated helpers.</summary>
    internal required string InstanceName { get; init; }

    /// <summary>Gets the arguments, without the instance.</summary>
    internal required IReadOnlyList<VfuncArgument> Arguments { get; init; }

    /// <summary>Gets the value the slot answers.</summary>
    internal required ReturnPlan Return { get; init; }

    /// <summary>Gets what the trampoline does with the answer.</summary>
    internal required VfuncReturnBucket ReturnBucket { get; init; }

    /// <summary>
    /// Gets the C# expression a chain-up answers when the parent class leaves
    /// the slot null, or <see langword="null"/> when there is no documented
    /// default and the chain-up throws instead.
    /// </summary>
    internal string? NullSlotDefault { get; init; }

    /// <summary>
    /// Gets the C# expression a trampoline answers when the managed override
    /// answered <see langword="null"/> and the caller of the slot does not
    /// tolerate that, or <see langword="null"/> when a null answer is legal.
    /// Named by the overlay key <c>vfuncNonNullReturns</c>.
    /// </summary>
    internal string? NonNullReturn { get; init; }

    /// <summary>
    /// Gets the C# expression a trampoline answers when the managed override
    /// threw, or <see langword="null"/> when the zero of the return type is a
    /// failure the caller of the slot reads as one. Named by the overlay key
    /// <c>vfuncFailureValues</c>.
    /// </summary>
    internal string? FailureValue { get; init; }

    /// <summary>
    /// Gets the hand written sentence the documentation of the slot carries, or
    /// <see langword="null"/> when it has none. Named by the overlay key
    /// <c>vfuncDocNotes</c>.
    /// </summary>
    internal string? DocNote { get; init; }

    /// <summary>
    /// Gets the statements the trampoline runs first thing inside its try,
    /// before the override is invoked. Named by the overlay key
    /// <c>vfuncGuards</c>; empty for a slot whose trampoline stores no out.
    /// </summary>
    internal IReadOnlyList<string> GuardBefore { get; init; } = [];

    /// <summary>
    /// Gets the statements the trampoline runs once the override has answered
    /// and the non negative guards have passed, before any out is stored. Named
    /// by the overlay key <c>vfuncGuards</c>; empty for a slot whose trampoline
    /// stores no out.
    /// </summary>
    internal IReadOnlyList<string> GuardAfter { get; init; } = [];

    /// <summary>
    /// Gets the statements the trampoline runs first thing inside the finally
    /// block of its try, on every exit and ahead of its own cleanup. Named by
    /// the overlay key <c>vfuncGuards</c>; empty for a slot whose trampoline
    /// stores no out.
    /// </summary>
    internal IReadOnlyList<string> GuardFinally { get; init; } = [];
}
