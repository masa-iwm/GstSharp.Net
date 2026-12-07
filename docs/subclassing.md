# GObject subclassing in GstSharp.Net — design

Status: **approved design**; every stage of §10 — 0, 1, 2a, 2b, 3a, 3b and
3c — has shipped. §11 is the guide to what shipped; everything before it is
the design the implementation follows.
Scope: class-struct ABI, vfunc overrides, managed type registration.
Audience: contributors to the runtime (`src/GstSharp.Net/Core`) and the
generator (`generator/GstSharp.Generator`); §11 is for applications.

---

## 1. Goal and non-goals

### Goal

Let application code written in C# derive from wrapped GObject classes and
have GStreamer call the managed overrides through the native vtable — under
the constraints this binding is built on: NativeAOT-first, zero reflection on
runtime paths, everything dispatched through static function pointers.

The classes that matter, in order:

1. **`Gst.Element`** (`<class name="Element" glib:type-struct="ElementClass">`
   in `Gst-1.0.gir`) — the root of everything an application can plug into a
   pipeline. Key vfuncs: `change_state` (invoker `change_state`),
   `request_new_pad` (invoker `request_pad`), `release_pad`, `set_state`,
   `provide_clock`, `send_event`, `query`, `post_message`, `set_context`
   (16 `<virtual-method>` elements on the class).
2. **`GstBase.BaseSrc` / `GstBase.PushSrc`** (`BaseSrcClass`,
   `PushSrcClass` in `GstBase-1.0.gir`) — custom sources. Key vfuncs:
   `create`, `fill`, `alloc`, `start`, `stop`, `is_seekable`, `get_size`,
   `unlock`, `unlock_stop`, `set_caps`, `get_caps`, `fixate`, `query`,
   `event`. `do_seek` and `prepare_seek_segment` lend a `GstSegment` by
   pointer for the slot to write into; so do `BaseTransform::filter_meta`,
   `AudioFilter::setup` and the `set_info` of the video classes. A boxed
   wrapper that copied what it is handed would lose every write the override
   made, so those slots are bound through a *borrowing* boxed wrapper instead,
   which is detached again when the trampoline returns (§11). A record with no
   boxed type behind it - a video frame, a ring buffer specification - has no
   copy to make and is lent as it is, and its wrapper is detached the same way
   when the trampoline returns (§11).
3. **`GstBase.BaseSink`** (`BaseSinkClass`) — custom sinks: `render`,
   `preroll`, `render_list`, `set_caps`, `get_caps`, `start`, `stop`,
   `unlock`, `unlock_stop`, `propose_allocation`, `query`, `event`.
4. **`GstBase.BaseTransform`** (`BaseTransformClass`) — in-pipeline
   filters: `transform`, `transform_ip`, `transform_caps`, `fixate_caps`,
   `set_caps`, `accept_caps`, plus the two **data** fields
   `passthrough_on_same_caps` and `transform_ip_on_passthrough` that sit in
   the class struct before the vfunc slots.
5. **`Gst.Bin`** (`BinClass`) — custom containers: `add_element`,
   `remove_element`, `handle_message`.

A forward driver is **GES**: authoring a custom GES source ultimately needs a
registered `GstElement` subclass. The GES module itself is already bound and
works with the elements the libraries provide; what it could not do until
this design's stage 3a landed is instantiate a *managed* element by type name
(§5.4), which is what a custom GES source amounts to.

### Non-goals (this design, all stages)

* **Overriding `GObjectClass.dispose` / `finalize`.** Those vfuncs run when
  the managed wrapper may already be collected or mid-release; the
  interaction with the toggle-ref lifecycle is not resolvable in general.
  Subclasses that need teardown use the `change_state` NULL transition for the
  native-driven teardown of a live element, and the wrapper's own
  `protected virtual void Dispose(bool disposing)` (`Gst.GObject.Object`,
  already there, no runtime change needed) for the owner-initiated teardown of
  an instance the caller knows nothing else drives — an override there acts
  only when `disposing` is `true`, since the finalizer runs it with `false`,
  and chains up to `base.Dispose(disposing)` — which is the same scope
  the dispose doctrine of §8 draws ("Dispose doctrine extends unchanged":
  disposing an instance native code still drives is a documented misuse). No
  hook on the `dispose` / `finalize` *slots* is offered at all: as §8's
  "Finalization of an unreferenced subclass instance" spells out, the managed
  wrapper is provably gone before either of them runs.
* **Defining new GObject interfaces** from managed code. (Implementing an
  existing one landed in stage 3b, see §5.7.)
* **Dynamic types** (`g_type_register_dynamic`, `GTypeModule`) and full
  GStreamer plugin authoring (`gst_plugin_register_static`,
  `gst_element_register` making the type constructible by factory name).
  Plugin-style registration became possible when native-initiated
  construction landed (stage 3a, §5.4), but shipping a loadable plugin is out
  of scope for this design.
* **Installing properties and signals** on managed types
  (`g_object_class_install_property`, `g_signal_newv`) — not needed for the
  first usable sources/sinks. (Landed in stage 3b, see §5.6.)
* **Class finalization** — managed types are static types; their classes are
  never finalized (`class_finalize = NULL`, `base_init = NULL`,
  `value_table = NULL`).
* **32-bit validation.** The ABI probes (`tests/GstSharp.IntegrationTests/
  AbiProbeTests.cs`) assume the 64-bit layouts; that assumption carries over.

---

## 2. Where the repo stands today (survey result)

What the design builds on, with the exact names:

* **Wrapper interning + toggle refs** — `Gst.GObject.Object`
  (`src/GstSharp.Net/Core/GObject/Object.cs`): a
  `ConcurrentDictionary<nint, ToggleRef> Wrappers` interning table, a
  `ToggleRefs` identifier table (toggle `data` is a counter id, never a
  `GCHandle`), `FromNative(nint, Transfer)` as the only supported wrap path,
  finalizers that enqueue releases into `PendingReleases`, drained by
  `DrainPendingReleases()`. The wrapper is held strongly while native code
  holds any reference besides the toggle ref.
* **Type → factory dispatch** — `Gst.GObject.TypeRegistry`
  (`Core/GObject/TypeRegistry.cs`): a frozen dictionary of
  `nuint (GType) → TypeEntry { delegate*<nint, Transfer, object> Factory }`,
  fed by `NativeModule` tables that every generated assembly registers from a
  module initializer (`GstModule.Initialize`, `Generated/_Module.cs`,
  `ModuleTypeEntry`). `TypeRegistry.GetInstanceType(nint)` already reads the
  `GType` through the instance's class pointer
  (`*(nuint*)(*(nint*)handle)`) — the exact trick vfunc dispatch and
  `class_init` discrimination will reuse. Walking `g_type_parent` gives the
  ancestor fallback, reported once per type via the `Fallback` event.
* **Signals** — `SignalRegistry.Connect` passes `[UnmanagedCallersOnly]`
  statics plus a `CallbackHandle` (`GCHandle` in `user_data`, freed by
  `CallbackHandle.ClosureNotify`); the generated per-signal trampolines (e.g.
  `Element.PadAddedTrampoline` in `Generated/Element.cs`) already prove the
  **reverse-marshalling direction**: native → managed with
  `Object.FromNative(..., Transfer.None)`, `try/catch` →
  `ExceptionTrap.Report`. `DynamicSignalClosure` shows the closure/meta-
  marshal route for signature-generic dispatch.
* **Generator** — `GirReader` already parses everything subclassing needs:
  `glib:type-struct` (on `GirClass`/`GirInterface`), `glib:is-gtype-struct-for`
  (on `GirRecord`), and `<virtual-method>` into `GirVirtualMethod`
  (79 occurrences in `Gst-1.0.gir` alone). Today the `Classifier` maps class
  structs to `TypeKind.GTypeStruct`, which `Classifier.IsSkipped` drops
  entirely, and `InterfaceEmitter` states "The virtual methods of an
  interface are not bound". So the data is parsed and deliberately unused —
  the postponement was in emission, not in parsing.
* **Class surface** — generated classes are `partial`, non-sealed, with a
  `protected (nint, Transfer)` constructor; abstract gir classes stay
  `abstract` and carry a private `Concrete` subclass for the registry
  (`ClassEmitter.ConcreteName`). A user assembly can chain to that constructor
  and wrap a native subtype (see [`docs/modules.md`](modules.md)); what it
  cannot do is define a *new* `GType`, which is what §5.3 is about.
* **ABI validation** — `AbiProbeTests` asserts constant sizes/offsets of
  `MiniObjectRaw` (64 bytes), `BufferRaw` (112), `MapInfo` (104) and probes
  dynamically against values the library wrote. This is the template for
  class-struct validation (§6).
* **Quality gates** — warning-free build, byte-identical double generation,
  `CensusTests` (fixed emission counts), ABI probes, AotSmoke publish with
  zero AOT warnings. Every stage below has to keep all five green.

---

## 3. Type registration

### 3.1 `g_type_register_static`, not `_simple`

`GObject-2.0.gir` declares both. `g_type_register_static_simple` takes
`(parent_type, type_name, class_size, class_init, instance_size,
instance_init, flags)` — **no `class_data`** — and is marked
`introspectable="0"`. `g_type_register_static` takes a full `GTypeInfo`,
whose `class_data` member is delivered as the second argument of
`GClassInitFunc`. Since NativeAOT forces a **single shared**
`class_init` for all managed subclasses (no per-type codegen), a
discriminator pointer is required, and `GTypeInfo.class_data` is the channel
GObject provides for exactly that. Decision: **`g_type_register_static`**
with a blittable `GTypeInfo` mirror.

`GTypeInfo` (gir record `TypeInfo`, fields in order): `class_size`
(**guint16**), `base_init`, `base_finalize`, `class_init`, `class_finalize`,
`class_data`, `instance_size` (**guint16**), `n_preallocs` (guint16),
`instance_init`, `value_table`. The 16-bit size fields are a real
constraint the mirror must spell (`ushort`), not `int`.

### 3.2 Sizes come from the running library

`class_size` and `instance_size` are **not** taken from the gir or from
compile-time constants. They are read at registration time with
`g_type_query(parent_type)` (gir record `TypeQuery`: `type`, `type_name`,
`class_size`, `instance_size`, both guint):

* `info.class_size  = (ushort)query.class_size;`
* `info.instance_size = (ushort)query.instance_size;`

A managed subclass adds **zero native bytes** — all per-instance state lives
in C# fields of the wrapper (§5.1). With sizes taken from the running
library, registration is layout-agnostic: nothing breaks if a newer
GStreamer grows a class within its padding, because the only offsets the
runtime touches are the vfunc slots it patches, and those are frozen ABI
(§6).

### 3.3 The registration record and the shared init callbacks

New runtime surface (names provisional), hand-written in
`src/GstSharp.Net/Core/GObject/`:

```
Gst.GObject.SubclassRegistry            // static; owns all registrations
Gst.GObject.SubclassDescriptor          // one managed subclass:
    GType ParentType                    //   resolved parent (native call)
    string TypeName                     //   GType name, validated
    ClassInitializer                    //   managed delegate: runs inside class_init
    delegate*<nint, Transfer, object>?  //   optional wrap factory (stage 3)
    nint ParentClass                    //   captured in class_init (chain-up)
    // per-slot patch list: (slot offset in class struct, UCO function pointer)
```

Registration flow (`SubclassRegistry.Register(descriptor)` → `GType`):

1. Take a lock; if `g_type_from_name(descriptor.TypeName)` already resolves,
   fail loudly (double registration is a caller bug).
2. `g_type_query(parent)` → fill a stack `GTypeInfo` with the shared
   `&ClassInit` / `&InstanceInit` `[UnmanagedCallersOnly(CallConvs =
   [typeof(CallConvCdecl)])]` statics and `class_data` = a **counter
   identifier** (the same doctrine as `Object.ToggleRefs`: never a raw
   `GCHandle` as a native-held pointer; here the class is immortal so a
   `GCHandle` would actually be safe, but the id-table keeps one uniform
   rule).
3. `g_type_register_static(parent, name, &info, 0)`.
4. Enter the new `GType` into two tables: `SubclassRegistry`'s own
   `GType → SubclassDescriptor` map, and — when a wrap factory is present —
   `TypeRegistry` (so `Object.FromNative` can construct the right wrapper for
   a native-created instance; without one the type is C#-initiated-only,
   §5.4). `TypeRegistry` has no entry point for an already-resolved `GType`
   today — `ModuleTypeEntry` wants a `get_type` function pointer — so this
   needs a small new API, e.g.
   `TypeRegistry.RegisterSubclass(GType, delegate*<nint, Transfer, object>)`.

The shared callbacks:

```csharp
[UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
static void ClassInit(nint gClass, nint classData)
{
    try
    {
        // *(nuint*)gClass is the GType of the class being initialised —
        // the same read TypeRegistry.GetInstanceType does one hop later.
        SubclassDescriptor d = Lookup(*(nuint*)gClass, classData);
        d.ParentClass = GObjectNative.TypeClassPeekParent(gClass);
        PatchDeclaredSlots(gClass, d);   // writes UCO pointers into slots
        d.ClassInitializer?.Invoke(new ClassConfig(gClass, d)); // metadata, pad templates
    }
    catch (Exception e) { ExceptionTrap.Report(e); }
}

[UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
static void InstanceInit(nint instance, nint gClass)
{
    // Deliberately (almost) empty: NO wrapper is created here. See §5.2.
}
```

`ClassInit` runs while GObject holds its type lock; the managed code inside
it must stay narrow (patch slots, install pad templates/metadata) and must
not wander into paths that wrap arbitrary objects.

New `GObjectNative` imports needed: `g_type_register_static`,
`g_type_query`, `g_type_class_peek_parent`, `g_type_class_ref`,
`g_type_class_unref`, `g_object_new` (or `g_object_new_with_properties`),
and `g_type_add_interface_static`. All on the existing `"GObject"`
logical library name (`NativeNames`).

### 3.4 NativeAOT constraints, restated as rules

* Every function pointer handed to GObject is an `[UnmanagedCallersOnly]`
  static (`class_init`, `instance_init`, every vfunc trampoline). No
  `Marshal.GetFunctionPointerForDelegate`, no delegates crossing the
  boundary — same doctrine as `SignalRegistry` and the generated signal
  trampolines already follow.
* No reflection anywhere: which vfuncs a subclass overrides is **declared
  explicitly** at registration (§4.2); the runtime never inspects
  `GetType().GetMethod(...)`.
* Per-subclass behavior is reached through ordinary C# virtual dispatch on
  the interned wrapper — the one polymorphism NativeAOT gives for free.
* Registration must happen after the native libraries are loadable; the
  natural shape is a lazy, locked, idempotent `GetGType()` per managed
  subclass type, mirroring how `TypeRegistry.Freeze()` defers `get_type`
  calls.

### 3.5 GType naming

GType names must be unique per process, start with a letter, length ≥ 3,
charset `[A-Za-z0-9_+-]`. Proposal: the registration API takes an explicit
`TypeName` (recommended pattern `"MyAppMySrc"`); no automatic derivation
from the CLR name in stage 0/1 (open question §9 whether a default derived
name is worth the collision risk).

---

## 4. Vfunc override dispatch

### 4.1 Trampoline shape: per-slot, shared across all managed subclasses

One `[UnmanagedCallersOnly]` static per vfunc slot per base class — e.g. a
single `ChangeStateTrampoline` serves every managed `Element` subclass. The
trampoline mirrors the generated signal trampolines
(`Element.PadAddedTrampoline`) exactly in error discipline:

```csharp
[UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
static int ChangeStateTrampoline(nint element, int transition)
{
    try
    {
        if (Gst.GObject.Object.TryGetInterned(element) is Gst.Element managed)
        {
            return (int)managed.OnChangeState((Gst.StateChange)transition);
        }

        // No live wrapper (construction window, or post-Dispose):
        // behave as if the slot had not been overridden.
        return (int)ChainUpChangeState(element, (Gst.StateChange)transition);
    }
    catch (Exception e)
    {
        Gst.Interop.ExceptionTrap.Report(e);
        return (int)Gst.StateChangeReturn.Failure;   // per-slot error default
    }
}
```

Three load-bearing decisions in that shape:

* **Lookup, never fabricate.** `Object.FromNative` creates a wrapper when
  none is interned (via `TypeRegistry.TryCreateWrapper`), which is exactly
  wrong inside a vfunc: during `g_object_new` the wrapper does not exist yet,
  and fabricating one would install a toggle ref that collides with the one
  the constructor is about to install (the `Object(nint, Transfer)`
  constructor throws on a live double-wrap by design). A new internal
  `Object.TryGetInterned(nint)` consults only the `Wrappers` table.
  **Doctrine: vfunc dispatch only dispatches to an interned live wrapper;
  otherwise it chains up.** This single rule covers the construction window,
  the post-`Dispose` window, and vfuncs fired from `GObjectClass.constructed`
  or property-setting during `g_object_new`. It is the rule for an instance
  C# is constructing, whose constructor is about to install the toggle
  reference. An instance *native* code constructs has no such constructor
  waiting for it, and stage 3a gave the dispatch a second step for it: the
  wrapper of a registered managed subclass is fabricated on the first slot
  that arrives, even one that arrives inside `g_object_new` (§5.4).
  An instance-`qdata` side channel (`g_object_set_qdata`) was considered as
  the lookup and rejected: it would duplicate what the interning table
  already is, cost a per-instance native write, and need a lifecycle of its
  own next to the toggle ref — the `Wrappers` table stays the single source
  of truth.
* **Managed override = C# `protected virtual`.** The wrapper base (e.g.
  `Gst.Element`) grows `protected virtual StateChangeReturn
  OnChangeState(StateChange transition)` whose base implementation chains up.
  Per-subclass routing is ordinary vtable dispatch on the managed side; the
  native side sees one static pointer.
* **Exceptions never unwind into native frames.** `ExceptionTrap.Report` +
  a per-slot error default: `StateChangeReturn.Failure`, `FlowReturn.Error`,
  `FALSE`, `NULL` — following the table the hand-written
  `AppSink.SetSimpleCallbacks` documentation already established for its
  callbacks. On exception the trampoline returns the error default and does
  **not** chain up (chaining after side effects already happened is less
  predictable than failing the operation).

### 4.2 Only declared slots are patched — and why "patch everything" is wrong

Patching every slot with a managed default that chains up looks attractive
(zero override metadata) but is **semantically incorrect**, not merely slow:
GStreamer inspects slot **presence**. `GstBaseTransform` decides
passthrough/in-place behavior from whether `transform` / `transform_ip` are
non-NULL; `GstBaseSrc` picks its data-production strategy from which of
`create` / `alloc` / `fill` are set; `GstElement` treats a non-NULL
`request_new_pad` as "has request pads". Blanket patching would flip those
decisions for every managed subclass. Also, per-buffer slots
(`BaseSrc.fill`, `BaseTransform.transform`) must not pay a managed
transition when not overridden.

Therefore: at registration the subclass **declares** the set of slots it
overrides (a flags value or builder calls on the descriptor), and only those
slots are written in `ClassInit`. The C# `OnX` virtual and the declaration
are two statements of the same fact; keeping them in sync is a documented
contract in stage 0/1, and `GstSharp.Net.Analyzers` now guards it:
**GST0003** reports an `OnX` override whose slot the registration does not
declare, **GST0004** the converse — a declared slot with no override. See
`docs/analyzers.md`.

### 4.3 Parameter marshalling

The trampolines reuse the exact conversions the generated signal trampolines
and generated methods already use, driven by the same gir data
(`<virtual-method>` carries full `<parameters>`/`<return-value>` with
transfer annotations, e.g. `change_state` takes
`StateChange` and returns `StateChangeReturn`, both plain enums;
`request_new_pad` takes `PadTemplate*` (wrap `Transfer.None`), `utf8` name,
`Caps*`, returns a `Pad*` the **caller assumes** — see below):

* GObject-derived parameters: `Object.FromNative<T>(ptr, Transfer.None)` —
  borrowed for the call, same as signal args.
* MiniObjects (`GstBuffer` in `BaseSink.render`, `GstQuery` in `query`):
  wrap with the existing MiniObject borrow-with-ref doctrine; transfer-full
  parameters (a vfunc that consumes) adopt.
  **Amended in stage 1**: borrow-with-ref does not work for a vfunc that has
  to *write* to what it is given. `gst_buffer_map_range` refuses a write
  mapping on a buffer that anybody else holds, so the reference the wrapper
  would take makes `BaseTransform.transform_ip` — whose buffer GStreamer has
  already made writable — unwritable. Transfer-none mini object parameters are
  therefore wrapped by a true borrow (`Gst.Interop.Borrowed`): no reference is
  taken, and disposing the wrapper only detaches it, so a wrapper that outlives
  the call throws instead of releasing what it never owned. Transfer-full
  parameters adopt, unchanged.
* Out parameters (`get_state`'s `GstState *state, *pending`): write-back
  through pointers, the same plan shapes `MarshalPlanner` already produces
  for generated methods, mirrored.
* **Transfer-full returns**: the two families answer differently. A returned
  **GObject** keeps its wrapper's own reference (the toggle ref owns it) and
  the trampoline takes an extra `g_object_ref` on the handle before returning
  it. A returned **mini object** is *handed over*: the trampoline detaches the
  wrapper and passes the reference it held on, minting nothing, so the buffer
  an override produced is writable downstream and a pooled one is back in its
  pool when the slot returns instead of waiting for a finalizer. The wrapper
  throws from then on, exactly like the wrapper of an argument the slot
  consumed, and an override that needs the object afterwards copies or refs it
  first. A wrapper that only *borrows* the mini object has no reference to give
  away and gets one minted for the caller, which is what an override answering
  the very object it was lent relies on. For a **transfer-none** object return
  (`create_ringbuffer`, `create_new_pad`, `create_source`, `request_new_pad`,
  `paste`) no reference is added on the way out, because the caller takes one
  of its own from the answer — `gst_object_set_parent`, `gst_element_add_pad`,
  `gst_bin_add`, `gst_object_ref` (`request_new_pad`) and `g_object_ref_sink`
  (`paste`) all do. What a managed override answers
  is never floating (the wrapper sank it when it was built), so that is a plain
  reference and element and wrapper co-own the object; the `vfuncDocNotes`
  entry of the slot spells out which call site takes it, and the generator
  refuses such a slot without one (`GEN0047`).

### 4.4 Chaining up

`ClassInit` captures `g_type_class_peek_parent(gClass)` into the descriptor
(§3.3). One **static** chain-up core per slot reads the parent's slot
through the class-struct mirror and calls it as a raw function pointer; the
trampoline fallback (§4.1) and a `protected` instance wrapper both call it.
The generator writes both out of the same plan the trampoline is written
from, so the sketch below is what the emitted code looks like and not
something anybody types:

```csharp
// Static core: shared by the trampoline's no-wrapper fallback and the
// protected instance helper below.
static StateChangeReturn ChainUpChangeState(nint element, StateChange transition)
{
    var parent = (ElementClassRaw*)DescriptorFor(element).ParentClass;
    var slot = (delegate* unmanaged[Cdecl]<nint, int, int>)parent->ChangeState;
    // GstElement's own change_state is never NULL; slots that may be NULL
    // return the documented default instead.
    return (StateChangeReturn)slot(element, (int)transition);
}

protected StateChangeReturn ChainUpChangeState(StateChange transition) =>
    ChainUpChangeState(Handle, transition);
```

A NULL parent slot maps to the per-slot documented default (`TRUE`,
`GST_FLOW_OK`, "not handled" ...), stated in the helper's doc comment.
Chain-up helpers are `protected` on the same base class that carries the
`OnX` virtual.

**Managed-derives-from-managed is a trap the descriptor lookup must not
fall into.** GObject builds a derived class by copying the parent's class
struct, so for `B : A : Element` (both managed, both declaring
`change_state`) B's slot holds the shared trampoline before B's own
`class_init` runs, and B's captured `ParentClass` is **A's class — whose
slot is the same trampoline**. A chain-up that resolves the descriptor from
the instance's exact `GType` would call back into itself: infinite
recursion. C# virtual dispatch already collapses the managed override
levels into one `OnChangeState` call, so the only correct chain-up target
is the native implementation *below the entire managed stack* — the
`ParentClass` captured by the **base-most managed registration that
declared the slot** (found by walking descriptors up the `GType` chain).
Decision: **stage 0/1 requires the registered parent to be a
native, binding-wrapped type** — deriving a managed subclass from another
managed subclass is unsupported until the descriptor walk lands — and with
that restriction the single-level `DescriptorFor` sketch above is correct
as written.

---

## 5. Managed instance state and construction

### 5.1 State lives on the wrapper, instance adds zero native bytes

All per-instance state of a managed subclass is ordinary C# fields on the
subclass instance. `instance_size` equals the parent's (§3.2), so there is
no native field layout to design, no offsets to keep, nothing for the ABI
probes to learn per subclass — and the state's lifetime rides on the
interning + toggle-ref machinery that already exists (§8).

### 5.2 C#-initiated construction (stage 0/1: the only flow)

```
new MySrc()                                  (user code)
  └─ MySrc ctor : base(construction args)
       └─ [Base subclass ctor] resolves GType (lazy Register, §3.3)
            calls g_object_new(gtype, NULL)
              ├─ GObject allocates instance, runs InstanceInit  → no-op
              ├─ constructed / property notify may fire vfuncs  → trampolines
              │    find no interned wrapper → chain up (§4.1)
              └─ returns handle (floating: GstElement is GInitiallyUnowned)
       └─ chains to the existing Object(nint, Transfer.Full) ctor:
            IsFloating(handle) → g_object_ref_sink   (wrapper owns 1 ref)
            interns wrapper, installs toggle ref
  └─ from here every vfunc dispatches to the managed instance
```

The existing constructor logic in `Object.cs` needs **no change** for this
flow: `g_object_new` on an initially-unowned type returns a floating
reference; the `IsFloating` branch ref-sinks it, the wrapper ends up owning
exactly one reference, and interning happens before user code can hand the
element to anything native. The only true blind spot is vfuncs fired
*during* `g_object_new`, and the lookup-don't-fabricate rule (§4.1) makes
those behave as un-overridden — the same behavior a C subclass would get if
it guarded against a partially constructed self.

One ordering caveat to state in docs: C# instance field initializers run
before the base constructor completes, but virtual `OnX` overrides can be
invoked (post-construction) before a *derived* constructor body finishes if
the user hands the element out of its own constructor. That is the ordinary
C# virtual-call-in-constructor caveat, not a binding defect.

### 5.3 The constructor accessibility problem (repo-visible decision)

Generated wrappers now expose `protected Element(nint handle, Transfer
transfer)`, which a user assembly can chain to — that is what
[`docs/modules.md`](modules.md) is built on. It is not enough here: a managed
subclass defines a *new* `GType` and its instances are created rather than
wrapped, so what the base has to offer is a construction path, not a wrap
path. Options:

* **(a) The `(nint, Transfer)` constructor, which is now `protected`.** It is
  the wrong door: it takes a handle that already exists, and it invites
  wrapping arbitrary handles from user code, which the interning doctrine
  discourages (`FromNative` is documented as the supported wrap path, and the
  constructor throws on double-wrap only at runtime).
* **(b) A dedicated construction type**: the base gains
  `protected Element(SubclassCtorArgs args)` where `SubclassCtorArgs` is a
  small struct only obtainable from the runtime's registration path
  (`SubclassRegistry.NewInstance<T>()` internally: resolve GType →
  `g_object_new` → wrap args). Misuse-resistant; the handle never appears in
  user code.
* **(c) Keep generated classes untouched; subclassable bases are
  hand-written `Custom/` partials** adding (b)'s constructor per class.

**Recommendation: (b) via (c) in stage 1, promoted into the generator in
stage 2** — i.e. the mechanism is (b), initially hand-written as `partial`
extensions in `src/GstSharp.Net/Custom/` and `src/GstSharp.Net.Base/Custom/`
for the closed set (Element, Bin, BaseSrc, PushSrc, BaseSink,
BaseTransform), then emitted by `ClassEmitter` for an allowlist once the
shape is proven. This keeps stage 1 free of generator changes and keeps the
public surface deliberate.

### 5.4 Native-initiated construction (stage 3a, landed)

`gst_element_register` + `gst_element_factory_make`, a base class building its
pad from a template that names a managed pad type, an `Aggregator` answering a
requested pad: all of these create the instance natively, and the managed
wrapper has to be **fabricated** on first contact. A subclass says how by
implementing `IManagedSubclass<TSelf>` and registering through the generic
`DefineSubclass<TSelf>` overload, which hands `TSelf.CreateWrapper` to
`TypeRegistry.RegisterSubclass`. The call is a static abstract one, compiled
per instantiation, so nothing reflects and NativeAOT keeps it.

The rules the fabrication follows:

* **It never sinks.** The instance belongs to whoever created it —
  `gst_element_factory_create_with_properties` complains about a non floating
  element, and `gst_object_set_parent`, `gst_element_add_pad` and
  `ges_layer_add_clip_full` all sink for themselves. The wrapper therefore takes
  a reference of its own and adopts the instance instead of sinking it. The
  reference the *call* was handed is settled separately by the entry point that
  was handed it: `Object.FromNative` drops a `Transfer.Full` one, and sinks a
  floating instance whatever the annotation says, because "transfer floating" is
  spelled `transfer-ownership="none"` in the gir and that is how
  `gst_element_factory_make` arrives. A trampoline is handed nothing and settles
  nothing.
* **The toggle reference is installed before `g_object_new` returns.** The
  instance already counts one reference from GObject's own instance init, and
  the GType lock is not held across instance init, `set_property` or
  `constructed`, so a fabrication that happens inside `g_object_new` — a pad a
  base class builds from a managed template — is safe.
* **One winner per instance.** Fabrication runs behind a gate keyed by the
  handle, and that gate is always taken *outside* the interning lock of
  `Object`: the factory ends in the `Object` constructor, which takes that lock
  itself. Without the gate, a streaming thread and an application thread could
  both build a wrapper for the same instance, and the loser's constructor would
  throw about a double wrap inside a reverse P/Invoke, which is a process abort
  under NativeAOT.
* **A C#-initiated construction suppresses it.** `new MySrc()` reaches the
  `Object` constructor only after `g_object_new` returned, so
  `SubclassType.NewInstance` pushes the type onto a thread-static stack of types
  being constructed and a fabrication for an instance of a type on that stack is
  refused. What happens instead is what always happened: no wrapper, chain up.
* **A disposed wrapper means chain up for ever.** Disposing the wrapper of a
  subclass instance sets a marker on the instance itself, and a marked instance
  is never fabricated again. It arrives as its nearest wrapped ancestor and its
  slots chain up, which is the same answer the surface gave before stage 3a.
  The marker is written by `Dispose` only. A wrapper the collector took —
  which can only happen while the toggle reference was the last reference,
  so the state it carried was already unobservable — is rebuilt with default
  state on the next contact; keep a reference to an instance whose managed
  state matters.
* **`CreateWrapper` runs on streaming threads, under GStreamer's locks.** It
  must forward its arguments to the constructor of the subclass and do nothing
  else: no property access, no pad operation, no waiting. It is also checked —
  the runtime compares the handle of the wrapper it got back with the one it
  asked for, and a wrapper of another instance is an `InvalidOperationException`
  with the wrong wrapper disposed.
* **The gate covers the constructor too.** It is held for the whole factory
  call, and that call is `CreateWrapper` *plus* the field initialisers of the
  subclass — they run before the arguments of the `: base(...)` call are
  evaluated — *plus* the body of the `(SubclassCtorArgs)` constructor. All
  three have to be empty or trivially cheap, by the same rule: no native call,
  no waiting, and **no wrapping of another instance of a managed type**. A
  constructor that reaches for a sibling — `GetStaticPad` of another element of
  the same type — takes gate(A) then gate(B) while another streaming thread
  takes gate(B) then gate(A). State that costs anything goes into the
  parameterless constructor, after its `this(...)` call, or behind a lazy
  field. No analyzer checks it — `GST0005` is about a `CreateWrapper` that
  throws its argument away, not about what a constructor body does — so it
  stays a rule you keep.
* **A constructor body that throws is cleaned up.** The base constructor interns
  the wrapper before the derived body runs, so a body that throws would leave a
  live, toggle-holding wrapper nobody is ever handed. The fabrication disposes
  it and rethrows — which also writes the disposed marker, so the instance
  chains up from then on, exactly as any other disposed wrapper leaves it.

A type registered through the plain non generic `DefineSubclass` registers no
factory and stays **C#-initiated-only**: a natively created instance of it falls
back to an ancestor wrapper, `TypeRegistry.Fallback` reports it once, and its
vfuncs chain up for ever.

### 5.5 Class configuration is part of registration

`class_init` must do more than patch vfuncs for the result to be usable:

* `gst_element_class_set_metadata` (longname/klass/description/author).
* `gst_element_class_add_pad_template` — **mandatory** for the GstBase
  classes: `GstBaseSrc`'s instance init fetches the class's `"src"` pad
  template to create its pad; a `BaseSrc` subclass whose class has no such
  template fails at instance init. Same for `BaseSink`'s `"sink"`. The names
  such a base class needs travel into the registration and are checked at the
  end of `class_init`, right after the class initialiser returned: a missing
  one is captured as a class initialiser that failed and rethrown by
  `DefineSubclass`, with the type name taken for the process like that of any
  other static `GType`.

The `ClassInitializer` delegate on the descriptor (§3.3) receives a
`ClassConfig` facade exposing exactly these operations, implemented over
the raw `gClass` pointer. `ClassConfig` derives from `ObjectClassConfig`, the
GObject level facade, which is what the class initialiser of a class that is
*not* an element is given: `Gst.Pad` and `GstBase.AggregatorPad` have no
metadata and no pad templates, so the generated `DefineSubclass` of such a
class asks for an `Action<ObjectClassConfig>?` instead. Deriving rather than
replacing is what keeps every `ClassConfig` call that was written before
compiling unchanged. Because the runtime (`Core/`) and the `Gst`
bindings share one assembly (`GstSharp.Net`), while `GstBase` bases live in
`GstSharp.Net.Base`, the facade is extensible per module rather than
hardcoded in Core.

### 5.6 Properties and signals a subclass installs (stage 3b, landed)

`ObjectClassConfig` grew two more class-init operations, so every subclassable
type has them and not only the elements:

```csharp
config.InstallProperty(ValueId, ValueSpec);              // ParamSpecX.New(...)
uint id = config.AddSignal("gstsharp-ping", SignalFlags.RunLast,
                           GType.None, [GType.Int], OnPing);
```

**Dispatch is by owner, so there is no chain up.** `object_set_property` picks
the class to call by the `owner_type` of the specification, not by the type of
the instance (gobject.c:2214-2217 / 2188-2191): a property an ancestor installed
is answered by the ancestor's own class struct and never travels through the
managed slot. So `Object.OnSetProperty`/`OnGetProperty` are the one pair of
`On<X>` members with no `ChainUp<X>` beside them — there is nothing below them
that could answer. The default arm of the `switch` calls `base.OnSetProperty`,
which warns about an identifier no property claims, the way GObject's own
`G_OBJECT_WARN_INVALID_PROPERTY_ID` does. Chaining a managed identifier up
would land in the parent's `switch (prop_id)`, which ignores the specification
entirely, and a numeric collision would silently write a field of the parent.

Redefining a property of an ancestor is legal — GObject documents it — and it
follows from the same rule that the redefinition *takes the name over*: install
a property called `name` on an `Element` subclass and `name=` in a pipeline
description reaches the managed setter and nothing else, so the element has no
name as far as `GstObject` is concerned. It is a sharp tool.

**Construct properties are refused** (`ArgumentException`). `g_object_new`
delivers every construct property — the value the caller named, or the default
of the specification when nobody named one — from inside the constructor
(gobject.c:2688-2709), before a wrapper can exist for an instance a C#
constructor is building; the fabrication is suppressed for the type being
constructed on this thread (§5.4). The value would therefore arrive for an
instance GStreamer created and vanish for one C# created. Construct-time state
belongs in the constructor of the subclass.

**Notifications.** Without `ParamFlags.ExplicitNotify` GObject emits `notify`
itself once the setter returns (gobject.c:2264-2266), and the managed setter
must stay silent or the change is announced twice. With the flag GObject stays
silent and the setter calls `Notify(pspec)` — which is `g_object_notify_by_pspec`,
safe from any thread and from inside a setter, queued when notifications are
frozen. `Notify` checks that the specification belongs to the object, because
GObject checks nothing there.

**The window inside `g_object_new`.** A property write can be the *first*
managed contact an instance ever has: `gst_parse_launch("… value=5 ! fakesink")`
creates the element with `gst_element_factory_create_with_properties`, so the
set_property slot runs before the caller of `ParseLaunch` has seen anything.
The trampoline fabricates the wrapper there, on the calling thread.

What that window *is* is worth stating exactly, because it is not the
fabrication-time window of §5.4. A plain property is not a construct property,
so GObject sets it after `constructed` has run and just before `g_object_new`
returns (gobject.c:2713-2721); `Object.Fabricate` releases the per-handle gate
before the trampoline calls the setter, so **no gate and no lock of the runtime
is held**, and a setter may call whatever it likes — `Notify(pspec)` above all,
which is what an `ExplicitNotify` property requires of it. GObject may have
frozen the notification queue for the duration of the call
(gobject.c:2674-2681), in which case the notification is delivered when it
thaws, a few lines later. What is *not* ready is everything around the
instance: it is in no bin, it has no peers, and nobody has been handed it.
Store the value; leave anything that needs a pipeline to the state change that
brings one. A write from another thread stays on that thread; nothing hops.

**No wrapper means warn and drop.** If `TryGetOrFabricate` answers nothing — an
instance of the type being constructed on this thread, or a wrapper that was
disposed — the slot logs a warning through GLib and returns. It cannot chain up
(above), and it must not throw across the native frame. The one case worth
naming is the rare one of §8: a fabricated wrapper that was collected is
rebuilt in its default state, so the managed side of an installed property is
lost with it. Keep a reference to a managed element you care about.

**Signals.** `AddSignal` wraps `g_signal_newv` — the array form, because
`g_signal_new` is variadic — with a `NULL` C marshaller, which asks GObject for
its generic marshaller and covers the `va_list` path as well. The class handler
is an ordinary `DynamicSignalHandler` wrapped in the same closure the
`ConnectSignal` path uses, with one difference: the class closure resolves the
instance without settling its reference, because it can be reached while the
instance is still floating. Two accumulators are offered, the two GLib exports:
`TrueHandled` (the signal has to return a boolean; the first handler that
returns `true` ends the emission) and `FirstWins`. Emission and subscription go
through the existing `EmitSignal` and `ConnectSignal`: a signal a managed
subclass defined is not special once it exists. `SignalFlags.MustCollect` is
dropped — it describes a variadic collection this binding never performs.

Specifications are owned as GObject owns them: `g_object_class_install_property`
sinks the specification and the pool takes a reference of its own, and the
runtime keeps one long-lived wrapper per installed specification so the property
slots have something to hand out without leaking a reference per call. That
wrapper is the one `OnSetProperty` and `OnGetProperty` receive; it is borrowed
for the call and must not be disposed. The wrapper the caller built is theirs
to dispose.

### 5.7 Interfaces a subclass implements (stage 3b, landed)

An interface is declared once per type — declaring the same one twice in one
registration is refused before the type exists — and it is declared when the
type is defined and nowhere else:

```csharp
private static readonly SubclassType Definition = DefineSubclass<FeedSrc>(
    "FeedSrc",
    ConfigureClass,
    new SubclassOptions { Interfaces = [URIHandlerImplementation.For<FeedSrc>()] },
    CreateOverride);
```

**Define time is the only window.** `g_type_add_interface_static` refuses a
type whose class initialisation has begun — the refusal starts the moment
`type_class_init_Wm` assigns `class.class`, which is before the first
`base_init` and long before the class initialiser of the type runs — so a call
from inside `configureClass` is a `g_critical` and nothing else. The
registration therefore attaches every declared interface between
`g_type_register_static` and `g_type_class_ref`, which is the one moment the
type exists and its class does not. GLib copies the `GInterfaceInfo`, so a
stack value is enough, and it fills the vtable in `interface_init`, which runs
*after* the class initialiser, on the thread that registered the subclass, over
memory that is never freed. The class-init rules apply there too: filling a
vtable writes function pointers and creates no wrapper.

`InterfaceImplementation` cannot be derived from outside the binding. The
binding hands out one ready made implementation per interface it supports, and
`GstURIHandler` is the first:

```csharp
internal sealed class FeedSrc : PushSrc, IManagedSubclass<FeedSrc>, IURIHandlerImplementation
{
    public static URIType UriType => URIType.Src;

    public static IReadOnlyList<string> Protocols => ["feed"];

    public string? GetUri() => _uri;

    public bool SetUri(string uri, out GException? error)
    {
        error = null;
        _uri = uri;
        return true;
    }
}
```

Three facts of the C interface show through:

* **The protocol list is pinned for the life of the process.** The element
  factory deep-copies it during registration, but
  `gst_uri_handler_get_protocols` hands the array of the *type* straight to its
  callers without copying, so it has to stay valid for as long as anyone can
  ask. `URIHandlerImplementation.For<TSelf>()` reads `Protocols` once, copies it
  into unmanaged memory and never releases it — the type is equally permanent.
  It is **one pin per type**: the vector is cached per `TSelf` and a second
  call answers the pointer the first one pinned, so a declaration that is asked
  for twice costs nothing. The validation does run on every call, so a wrong
  declaration is refused however often it is made. Nothing else reads the
  property.
* **A refusal always carries an error.** `gst_uri_handler_set_uri` synthesises
  none of its own, and `gst_element_make_from_uri` reads the message of the
  error of every candidate that refused — a null one is a crash there whenever
  GStreamer debugging is on. So a `SetUri` that answers `false` and leaves
  `error` null gets a `GST_URI_ERROR_BAD_URI` naming the type, and so does one
  that throws: the exception is reported to the trap, and the caller is told
  the URI was refused.
* **`GetUri` and `SetUri` run on the caller's thread**, whichever that is.
  `uridecodebin` asks on its autoplug thread, a pipeline description asks on
  the thread that parsed it, and `gst_element_make_from_uri` asks before the
  element is in a pipeline. Store the URI; do not open anything.

The two remaining slots, `get_type` and `get_protocols`, are asked about a
`GType` rather than about an instance: they answer out of the registration
table and never fabricate a wrapper, which is what lets `gst_element_register`
interrogate the type while no instance exists. That registration also refuses a
type without metadata, so a URI handler still calls `ClassConfig.SetMetadata`.

`GstColorBalance` is the second, and its shape is the opposite one: all four
slots (`colorbalance.h:75-82`) are handed an instance, so
`IColorBalanceImplementation` has four instance members and nothing static,
and `ColorBalanceImplementation.For<TSelf>()` has nothing to validate or pin:

```csharp
internal sealed class BalancedSink : VideoSink, IManagedSubclass<BalancedSink>, IColorBalanceImplementation
{
    private static readonly SubclassType Definition = DefineSubclass<BalancedSink>(
        "BalancedSink",
        ConfigureClass,
        new SubclassOptions { Interfaces = [ColorBalanceImplementation.For<BalancedSink>()] });

    // The four labels playsink needs before it uses an element at all.
    private static readonly string[] Labels = ["BRIGHTNESS", "CONTRAST", "HUE", "SATURATION"];

    private readonly ColorBalanceChannel[] _channels =
        Array.ConvertAll(Labels, label => ColorBalanceChannel.New(label, -1000, 1000));

    // Keyed by the labels captured at creation, not by the wrappers: a consumer
    // that disposes a wrapper it was handed disposes these very instances.
    private readonly ConcurrentDictionary<string, int> _values =
        new(Array.ConvertAll(Labels, label => KeyValuePair.Create(label, 0)));

    public ColorBalanceType BalanceType => ColorBalanceType.Software;

    public IReadOnlyList<ColorBalanceChannel> ListChannels() => _channels;

    public void SetValue(ColorBalanceChannel channel, int value)
    {
        string label = channel.Label ?? string.Empty;
        int clamped = Math.Clamp(value, channel.MinValue, channel.MaxValue);
        if (!_values.TryGetValue(label, out int previous) || previous == clamped)
        {
            return;
        }

        // Store the value, then announce the change: GStreamer fires nothing itself.
        _values[label] = clamped;
        As<IColorBalance>()!.ValueChanged(channel, clamped);
    }

    public int GetValue(ColorBalanceChannel channel) => _values.GetValueOrDefault(channel.Label ?? string.Empty);
}
```

`playsink` uses an element only when its channels carry all four labels
(`gstplaysink.c:1600-1606`), which is why the sample lists them.

Five facts of the C interface show through:

* **`list_channels` lends a list the element owns** (`transfer none`), and C
  has no way to say when a caller is done with it. The runtime therefore keeps
  the `GList` per instance, as native memory hung off the element with a
  `GDestroyNotify`, holding a reference to every channel in it. The same
  channels in the same order are answered with the same list; any other answer
  gets a new one, and the lists it replaced stay valid until the element is
  finalized, because a caller on another thread may still be walking one. The
  channels of an element change rarely (a device opened, a format negotiated),
  so what that keeps is a few nodes per change - unless the implementation
  makes new channels on every call, which leaks a list per call, and
  `playsink` asks on every value it sets.
* **A failed answer keeps the previous list.** A `ListChannels` that throws,
  answers `null` or holds a `null` or disposed entry is reported to the trap,
  and the caller gets the list it got before rather than none. `playsink`
  finds its channel in that list by label and then `g_assert`s that it did
  (`gstplaysink.c:1720` when it sets its video chain up, `:5548` in the
  `set_value` of its proxy channels, whenever a value is set on one of
  them), so a list that suddenly came back empty would abort the process
  there. The same assert is why the labels matter: `playsink` only uses an
  element that offers channels whose labels contain `BRIGHTNESS`, `CONTRAST`,
  `HUE` and `SATURATION`, and an element whose channels stop carrying the
  label it was chosen for takes the process down, which no binding can
  prevent.
* **Nothing is announced for the implementation.** `gst_color_balance_set_value`
  only calls the slot; firing `value-changed` is the implementation's job, the
  way `videobalance` does it after a change (`gstvideobalance.c:732-734`), and
  `playsink` listens for it to keep its own channels in step. The class handler
  slot of that signal, `value_changed`, is left as the interface initialised it.
* **`playsink` asks under its own object lock.** It calls `list_channels` and
  `get_balance_type` while it holds the lock of the `playsink` itself
  (`gstplaysink.c:1927-1940`, `:2135-2148`), so an implementation answers
  from state it already holds and does not post a message, change a state or
  call back into the pipeline from them - the same rule as "store the URI; do
  not open anything" above.
* **An empty answer is the C default.** Without a wrapper to answer - the
  window of §5.4 - or when a member throws, `get_value` answers the minimum of
  the channel and `get_balance_type` answers software, which is what
  `gst_color_balance_get_value` and `gst_color_balance_get_balance_type` answer
  for an element that implements neither (`colorbalance.c:192`, `:213-214`);
  `set_value` does nothing. A declaration put into the registration of a type
  that does not implement the interface answers the same and warns, naming the
  type the declaration was made for.

The managed type is presented to consumers the way any other is:
`As<IColorBalance>()` hands out a view the generated `ColorBalanceExtensions`
work on, and `playsink` drives the element through its own proxy channels,
rescaling each value into the range of the channel it found.

An interface an ancestor already implements is refused. GLib would allow it and
hand the subclass a copy of the ancestor's slots, but a managed implementation
has no way to chain up through those, so what would look like an override would
silently be a replacement.

---

## 6. Class-struct ABI: layout source, validation, versioning

### 6.1 Layout source: the gir type-struct records

The gir carries complete class-struct layouts. `<record name="ElementClass"
c:type="GstElementClass" glib:is-gtype-struct-for="Element">` lists, in
order: `parent_class` (`GstObjectClass`), the **data fields** `metadata`,
`elementfactory`, `padtemplates`, `numpadtemplates`, `pad_templ_cookie`,
then the vfunc fields `pad_added` … `set_context` (each with an inline
`<callback>` carrying the full signature), then
`_gst_reserved` with `fixed-size="18"` — i.e. `GST_PADDING_LARGE - 2`,
because `post_message` and `set_context` were carved out of the padding in
past minor releases. `BaseSrcClass` ends with `fixed-size="20"`
(`GST_PADDING_LARGE`, untouched); `BaseTransformClass` interleaves the two
`gboolean` data fields before its vfuncs. So class structs are **not**
vfunc-only tables — mirrors must lay out data fields and padding faithfully.

Emitted mirrors (stage 2; hand-written for the stage-0/1 set) are blittable
`LayoutKind.Sequential` structs in the `*Raw` style the repo already uses
(`MiniObjectRaw`, `BufferRaw`): pointer-sized `nint` slots for callbacks
(typed `delegate* unmanaged[Cdecl]<…>` fields where the chain-up helpers
want them), and the reserved tail as an inline array. None of the class
structs the design touches contain bitfields or `long`/`ulong` fields, so
there is no MSVC/MinGW layout divergence to manage (`CLong` not needed).

### 6.2 Validation: extend the ABI probe tests

`AbiProbeTests` gains class-struct probes in its existing two-tier style:

1. **Constant asserts**: `Unsafe.SizeOf<ElementClassRaw>()` and per-field
   offsets against constants derived from the headers, exactly like
   `MiniObjectRawMatchesTheHeaderLayout`.
2. **Dynamic probes against the running library**:
   * `Unsafe.SizeOf<ElementClassRaw>() == g_type_query(gst_element_get_type()).class_size`
     — the library is the ground truth for total size.
   * Slot-content probes: `g_type_class_ref(GST_TYPE_BIN)` and assert that
     `((ElementClassRaw*)klass)->ChangeState != 0` (GstBin overrides
     `change_state`; a wrong offset reads a null or unrelated field).
     Similar known-non-null slots exist for `BaseSrcClass.create` on
     `pushsrc`-derived types, etc.
   * A slot-content probe reads the class of a real element, so it names one.
     Those elements are the promise the Linux CI leg makes through
     `GSTSHARP_REQUIRED_ELEMENTS` in `.github/workflows/ci.yml`; the probes of
     the subclassable base classes use `audioconvert` (`BaseTransform`),
     `audiomixer` (`Aggregator`), `alsasink` (`AudioSink`), `videoconvert`
     (`VideoFilter`), `rawaudioparse` (`BaseParse`), `vorbisdec` (`AudioDecoder`),
     `vorbisenc` (`AudioEncoder`), `theoradec` (`VideoDecoder`) and
     `theoraenc` (`VideoEncoder`). Everywhere else `[RequiresElementFact]`
     skips the probe when the plugin is absent, so a leg that does not list an
     element loses the probe instead of failing.
3. **The end-to-end probe is a test subclass** (stage 0): register a managed
   `Element` subclass overriding `change_state`, run it through
   NULL→READY→NULL inside a `Gst.Pipeline`, assert the override fired with
   the right transitions and that chain-up returned `Success`. That test
   validates offsets, calling convention, and dispatch at once, on both CI
   legs (1.28 and the 1.24 floor — subclassing introduces no 1.28-only
   entry points, so `RequiresGStreamerFactAttribute` should not be needed
   for the core tests).

### 6.3 Across GStreamer versions

* GStreamer's ABI promise: class structs only grow by consuming their
  `_gst_reserved` padding; existing slot offsets never move within 1.x.
  The offsets the runtime patches have been stable since well before 1.24
  (the repo's declared floor, asserted by
  `AbiProbeTests.NativeVersionIsSupported`).
* Registration is robust against *newer* libraries automatically because
  `class_size` comes from `g_type_query` at run time (§3.2).
* A vfunc slot **introduced after 1.24** would need availability gating
  (`girs/overlays/platform-symbols.json` is the existing per-platform
  mechanism; a version floor per slot is the analogous overlay). None of the
  slots in the stage-1 set needs this; the mechanism is only designed, not
  built, until a gated slot exists.
* The generator regenerates mirrors from the 1.28 girs; a gir refresh that
  moves an offset (should never happen in 1.x) is caught by the constant
  asserts against the dynamic `class_size` probe disagreeing.

---

## 7. Generator involvement: generated vs hand-written

| Artifact | Stage | Produced by |
|---|---|---|
| `GObjectNative` imports (`g_type_register_static`, `g_type_query`, `g_type_class_peek_parent`, `g_type_class_ref/unref`, `g_object_new`) | 0 | hand-written (Core/Interop) |
| `GTypeInfo` / `GTypeQuery` blittable mirrors | 0 | hand-written (Core/GObject) |
| `SubclassRegistry`, `SubclassDescriptor`, shared `ClassInit`/`InstanceInit`, `Object.TryGetInterned` | 0 | hand-written (Core/GObject) |
| `ElementClassRaw`, `BaseSrcClassRaw`, … for the closed set | 0–1 | was hand-written; **deleted** in stage 2a, generated since |
| Subclass bases: `protected` ctor, `OnX` virtuals, `ChainUpX` helpers, vfunc trampolines, `ClassConfig` glue | 1 | was hand-written `Custom/` partials; **generated** since stage 2a |
| Class-struct mirrors for an **allowlisted** set of classes | 2a | generated (`ClassStructEmitter`) |
| Typed vfunc surface (`OnX` + trampoline + chain-up) from `<virtual-method>` | 2a | generated (`VfuncEmitter`), reusing `MarshalPlanner` plans in reverse (the `SignalEmitter` trampolines are the proof the reverse direction fits the planner) |
| Per module `ClassStructRegistry` for the ABI probes | 2a | generated (`ClassStructEmitter`) |
| Analyzer: override/declaration consistency | 2b | `GstSharp.Net.Analyzers` |
| Wrap factories via static abstract interface members, interface `interface_init` | 3 | generated + runtime |

Generator specifics for stage 2:

* **Allowlist, not everything**: `Gst-1.0.gir` alone declares ~40 type-structs;
  emitting vfunc surfaces for all of them is scope creep with no consumer.
  A new overlay key in `girs/overlays/fixups.json` (e.g. `"subclassable":
  ["Gst.Element", "Gst.Bin", "GstBase.BaseSrc", "GstBase.PushSrc",
  "GstBase.BaseSink", "GstBase.BaseTransform"]`) selects the set, the same
  way `forceOpaque` and `skip` already steer classification.
* The `Classifier` keeps `TypeKind.GTypeStruct` skipped as a *wrapper* type;
  the new emitter consumes the same records as raw mirrors only for the
  allowlisted classes' type-struct chain (a `BaseSrcClassRaw` embeds
  `ElementClassRaw` embeds `ObjectClassRaw` embeds `GObject.ObjectClass`
  layout — the parent chain must be emitted transitively, including the
  `GObject-2.0.gir` structs `TypeClass`/`ObjectClass`).
* Per-vfunc skip must exist from day one (some vfuncs have un-marshallable
  shapes — the same reality that produced the `skip` list for methods);
  the overlay grows a `skipVirtuals` list keyed
  `"Gst.Element::set_bus"`-style if needed. What landed is that list plus
  seven more keys, all documented in
  [`CONTRIBUTING.md`](../CONTRIBUTING.md): `vfuncDefaults` (what a chain-up
  answers for a NULL parent slot), `vfuncIdentityBuffers` (a buffer that may
  be handed back unchanged), `vfuncNonNullReturns` (a slot whose caller
  dereferences the answer), `vfuncDocNotes` (the part of a contract only the
  C implementation states), `vfuncSpans` (a counted block the slot only
  reads), `vfuncFailureValues` (what a trapped exception answers when the
  zero of the return type means something else) and `vfuncFloatingReturns`
  (a slot whose caller owns the floating reference of the answer, which no
  gir transfer kind spells).
* **Census**: new emission categories (class-struct mirrors, vfunc
  trampolines, subclass bases) get fixed counts in `EmissionCensus` /
  `CensusTests` — the existing gate against silent scope drift.
* Determinism/LF and double-generation byte-identity apply unchanged.

**Reading the base class's own state from inside an override.** A few of the
base classes keep a field an override legitimately wants to read, and the
generator exposes two shapes of them today: the `GstSegment` of `BaseSink`,
`BaseSrc`, `BaseTransform` and `BaseParse`, as `GetSegment()`, and the pair of
them that `AudioDecoder`, `AudioEncoder`, `VideoDecoder` and `VideoEncoder`
keep, as `GetInputSegment()` and `GetOutputSegment()`. Each method answers a
copy the caller disposes and takes no lock, which is what makes *where* it is
called the whole contract. The base class holds the locks its own writers take,
save two, around the overrides that may read the field: the pad holds
`STREAM_LOCK` around a chain, a getrange and a serialized event, and `BaseSink`
holds `PREROLL_LOCK` for the whole of its chain function, which is the lock an
instant rate change takes to rewrite the segment from the thread that sent the
event (`gstbasesink.c:4500-4562`). The four codec classes hold a `STREAM_LOCK`
of their own, a `GRecMutex` the class carries, around the frame slots for the
same reason. The two writes no lock covers while an override can run are a
duration query, or a position query in percent format, on a `BaseSink` in pull
mode, which rewrites the `duration` of its segment from whichever thread sends
it (`gstbasesink.c:5410`), and an instant rate change on the two decoders, which
rewrites the `flags` of the input segment under `OBJECT_LOCK` alone
(`gstaudiodecoder.c:2479-2481`, `gstvideodecoder.c:1618-1620`); each is one
word, so a copy never holds a torn value: it holds the old value or the new one,
or, for `flags`, which two statements rewrite (`&=` then `|=`), the old value
with the instant rate bits cleared between them. So inside one of those
overrides — `OnRender` or `OnPreroll`, `OnCreate` or `OnFill`, `OnTransform` or
`OnTransformIp`, `OnHandleFrame`, and `OnParse` on the two decoders — the read
is consistent in every field save those two words, and neither of them is ever
torn. Consistent is not the same as current for the output segment of a codec
class: the base class writes it only as it pushes the queued segment event
downstream, so the first `OnHandleFrame` after a new segment reads the previous
value. [`docs/ownership.md`](ownership.md) cites the four writers, and the two
places a segment event leaves the input segment untouched as well. Called from
anywhere else — a property setter, a bus handler, a thread of the subclass's own
— it still answers a segment and is still memory safe, but the segment may mix
the fields of two: `GstSegment` is flat and owns no pointer, so a racing rewrite
tears the value and nothing else. An override must not reach for a lock instead;
see item 8 of [`docs/modules.md`](modules.md) and
`## Fields the library rewrites` in [`docs/ownership.md`](ownership.md).

**Prerolling from a thread of your own.** `BaseSink.DoPreroll(obj)` binds
`gst_base_sink_do_preroll`: a buffer, or the first buffer of a list, goes
through `OnPrepare` and `OnPreroll`, an event or `null` only commits the state,
and then the call waits until the state changes (`gstbasesink.c:2484-2504`). It
is the one member of this chapter that comes with a lock, and the lock is the
exception to the paragraph above. The contract:

* `DoPreroll`, `Wait`, `WaitPreroll` and `WaitClock` all need `PREROLL_LOCK`
  on entry (`gstbasesink.c:2474`, `:2428`, `:2577`, `:2321`).
* The library already holds it inside `OnRender` and `OnRenderList`
  (`gstbasesink.c:3955-3966`), `OnPrepare` and `OnPreroll` (`:2512-2518`,
  `:3901-3908`), `OnWaitEvent` (`:3316`), a serialized `OnEvent`
  (`:3673-3683`), `OnUnlockStop` (`:4413`, `:4670`, `:5802`), `OnSetCaps`
  (`:3419`) and `OnGetTimes` (`:2153`, `:3822`). An override there calls
  `DoPreroll` directly. Calling `PrerollLock()` there deadlocks the thread on
  a non-recursive `GMutex`, and nothing detects it (`gthread.c:1275-1278`). A
  render override that waited on the clock calls `DoPreroll` to catch a
  PLAYING to PAUSED change made while the wait released the lock, which is
  what the decklink sinks do (`gstbasesink.c:2375-2383`, `:2412-2421`).
* It is not held in `OnUnlock` (`gstbasesink.c:4406-4411`, `:4660-4666`,
  `:5794-5799`), a non-serialized `OnEvent` or FLUSH_STOP (`:3661-3666`,
  `:3684-3687`), `OnStart`, `OnStop`, the `query` virtual method (not exposed,
  `:5665`), `OnActivatePull`,
  `OnProposeAllocation`, an override of `OnChangeState`, or on a thread the
  subclass owns.
* All four calls may release the lock and take it again inside
  (`gstbasesink.c:2379-2383`, `:1751-1757`, `:2440`), so managed state is not
  protected across them. `GMutex` belongs to the thread that took it: no
  `await` between `PrerollLock()` and `PrerollUnlock()`, because a release by
  another thread is undefined (`gthread.c:1293-1294`).
* The order is `STREAM_LOCK`, then `PREROLL_LOCK`, then the object lock
  (`gstbasesink.c:4089`, `:1684`, `:2343`, `:2274`): never take it while the
  object lock is held.
* On a thread the subclass owns, the shape is the one of
  `gstaudiobasesink.c:2296-2346`: `PrerollLock()`, then if `IsFlushing`
  `PrerollUnlock()` and stop, else `DoPreroll(buffer)` and `PrerollUnlock()`;
  release the lock in a `finally`, so an exception between the two does not
  leave it held.
  `IsFlushing` is load-bearing: `do_preroll` has no flushing check of its own,
  so a call after the flush was set waits for a signal that never comes. It is
  a raw read of a field the library reads and writes under this lock (writes
  at `gstbasesink.c:4667`, `:1796`, `:1817`; reads at `:3776`, `:2442`,
  `:1760`), so it is only meaningful while the lock is held. Pad deactivation
  sets the flush before it calls `OnActivatePull(false)`
  (`gstbasesink.c:4936-4938`), so a thread parked in `DoPreroll` returns
  `FlowReturn.Flushing` before that override joins it. A base class path that
  needs the lock calls `OnUnlock` first, without it, then takes it, then calls
  `OnUnlockStop` (`gstbasesink.c:4406-4413`, `:4660-4671`, `:5794-5803`): an
  `OnUnlock` override has to wake whatever else that thread may block in.
* The binding has no accessor for the stream lock of a pad, so a managed
  pulling thread pulls without `STREAM_LOCK`, where `gstaudiobasesink.c:2308`
  takes it. That is a divergence from the C shape, not an oversight in it.
* A pull mode sink sets the protected `CanActivatePull` to `true` in its
  constructor, before the sink pad is activated: `gst_base_sink_pad_activate`
  reads the flag and falls back to push mode without it (`gstbasesink.c:4738`).

`PrerollLock()`, `PrerollUnlock()` and `IsFlushing` are `protected`, and they
are for a thread the subclass owns, outside every override, and for nothing
else. That carves them out of the rule above and of item 8 of
[`docs/modules.md`](modules.md); every other override keeps to both.
`BaseSinkDoPrerollTests` in the integration tests drives the two shapes: a
render override after a clock wait, and a pull mode sink with its own thread.

---

## 8. Lifecycle: interaction with toggle refs and the finalizer queue

Mostly, subclassing *inherits* correctness from the existing design; the
document spells it out because the failure modes are subtle:

* **A managed subclass instance is not collected while native holds refs.**
  The `Object` constructor installs the toggle ref at interning; while any
  reference besides the toggle ref exists (a `GstBin` parent, a scheduled
  task, a posted message holding the src), `ToggleNotify` keeps the
  `ToggleRef` strong, so the wrapper — and every C# field on it, i.e. all
  subclass state — survives with no action from the user. This is the exact
  scenario toggle refs exist for, and it is already implemented.
* **Vfunc reentrancy is safe against collection**: a vfunc call implies the
  caller holds a native reference to the instance, which implies the toggle
  ref is in strong mode, which implies `TryGetInterned` finds a live
  wrapper. The only windows without a wrapper are construction (§5.2),
  after `Dispose`, and after the collector took a wrapper whose toggle
  reference was the last reference — the first two are covered by the
  chain-up rule (§4.1), the third by re-fabrication with default state for a
  `DefineSubclass<TSelf>` type (§5.4). Since stage 3b that third window is
  user-visible: the managed state behind an installed property lives on the
  wrapper, so a wrapper that was collected and re-fabricated answers the
  default of every property the type installed, and whatever was written into
  it is gone. Keep a reference to a managed element whose properties anyone
  reads.
* **Dispose doctrine extends unchanged**: GObject wrappers are never
  disposed except one's own pipeline after `SetState(Null)`. Disposing a
  managed subclass instance that native code still drives does not crash —
  `IsDisposed` flips, the interning entry is released, and subsequent vfuncs
  chain up — but the element silently loses its managed behavior. Document
  it as a misuse; consider a debug-time `ExceptionTrap`-reported diagnostic
  when a vfunc chains up because the wrapper was disposed (distinguishable
  from the construction window because the release path ran).
* **Finalization of an unreferenced subclass instance** (created, never
  added anywhere, dropped): wrapper goes weak once the toggle ref is the
  only reference; the GC collects it; the finalizer enqueues the release
  (`PendingReleases`); `DrainPendingReleases` drops the last ref; GObject
  destroys the instance. During destruction, `dispose`/`finalize` vfuncs
  run **with no wrapper** — which is precisely why overriding them is a
  non-goal (§1); patched *other* slots called during teardown chain up
  harmlessly.
* **The registration itself is immortal**: descriptors, patched class
  structs, and the parent-class pointer live for the process. No unload
  path exists (static GTypes cannot be unregistered), so no lifecycle
  design is needed there beyond "never free".

---

## 9. Risks and open questions

1. **Slot presence vs. C# overrides drifting apart** (declare `ChangeState`
   but forget to override `OnChangeState`, or vice versa). Mitigation:
   analyzer (stage 2); until then, the base `OnX` chains up, so the
   worst case of a spurious declaration is a redundant managed transition —
   except for presence-sensitive slots (§4.2), where a spurious declaration
   changes element behavior. Documentation must name the presence-sensitive
   slots explicitly.
2. **`ClassInit` runs under the GObject type lock.** Creating
   `PadTemplate` wrappers or calling back into wrapping paths from inside
   `ClassInitializer` touches `Object.Sync` and `TypeRegistry` — a
   lock-order interaction that does not exist today. Mitigation: the
   `ClassConfig` facade works on raw handles where possible (pad templates
   can be built before registration and only *added* inside class init);
   this needs a deliberate review during stage 0, plus a stress test.
3. **Vfuncs with hard shapes**: out-parameters that are arrays,
   caller-allocated structs, or transfer-full mini objects flowing *into*
   managed code. `MarshalPlanner` covers the forward direction and the
   signal trampolines cover simple reverse cases; a per-vfunc skip valve
   (§7) bounds the risk. The stage-1 hand-written set intentionally picks
   vfuncs with tame signatures.
4. **`request_new_pad` ownership**: returns a `Pad` the caller assumes;
   managed code returning a pad it also keeps a wrapper for needs the
   extra-ref rule (§4.3) verified against `gst_element_request_pad`'s
   actual unref behavior in an integration test.
5. **Native-initiated construction gap** — **closed in stage 3a.** A type
   registered through `DefineSubclass<TSelf>` states how its wrapper is built,
   and a factory-made instance of it arrives as the managed type with its
   overrides running (§5.4). What is left of the gap is the deliberate half:
   a type registered through the non generic `DefineSubclass` is still
   C#-initiated-only, and `TypeRegistry.Fallback` is still the diagnostic that
   names it.
6. **GES dependency direction** — **closed in stage 3c.** Authoring a custom
   GES source means GES instantiating a managed type, which lands squarely on
   §5.4. It does so by `GType` through an asset rather than by factory name,
   and the child contract below is what makes that reachable from C#.
7. **AotSmoke coverage**: the smoke sample currently exercises raw imports
   and core; a registered subclass must be added
   (`samples/AotSmoke`) so ILC reachability covers `UnmanagedCallersOnly`
   trampolines, the registration path, and the class mirrors — zero
   IL/AOT warnings stays a gate.
8. **GType name policy** (§3.5): explicit-only vs. derived default —
   decide when the registration API is reviewed.
9. **Interfaces**: settled in stage 3b and landed. `GstURIHandler` is the
   first concrete consumer of `g_type_add_interface_static` +
   `GInterfaceInfo.interface_init`, and `GstColorBalance` the second; both
   follow the same patch-declared-slots pattern on the interface vtable — but
   only at Define time, for the reason given in §5.7. `InterfaceEmitter`
   still binds no vfuncs of its own: what a managed type implements is a
   hand-written `InterfaceImplementation` per interface, not generated code.
10. **Properties on managed types**: settled in stage 3b and landed, on
    `ObjectClassConfig` rather than only on `ClassConfig` —
    `InstallProperty` (`g_object_class_install_property` inside `ClassInit`)
    and the `set_property`/`get_property` overrides of §5.6. What stays out is
    construct properties, for the reason given there.

    Property ids are one more thing that rests on the one-level rule — "a
    managed subclass cannot be derived from by another managed subclass"
    (§11, and the decision it comes from in §5.3). A managed class picks the
    ids its own `ClassInit` installs, and `OnSetProperty` is reached for "a
    property this very type installed"; with a managed type under a managed
    type the two `ClassInit` runs would number their properties independently
    and the child's ids would collide with the parent's.

---

## 10. Staged implementation plan

**Stage 0 — runtime primitives + proof (no generator change, no public API
promise).**
`GObjectNative` imports; `GTypeInfo`/`GTypeQuery` mirrors;
`SubclassRegistry` + shared `ClassInit`/`InstanceInit`;
`Object.TryGetInterned`; hand-written `ElementClassRaw` (+ its parent chain
`ObjectClassRaw`/`GstObjectClassRaw`/`GTypeClass`); construction path (§5.3
option b, internal). One **test-only** managed `Element` subclass in
`tests/GstSharp.IntegrationTests` overriding `change_state`: asserts
dispatch, chain-up, exception policy, toggle-ref survival inside a `Bin`,
and the class-struct ABI probes (§6.2). Gates: all five, AotSmoke gains the
registration path.

**Stage 1 — closed set of hand-written subclass bases (first public
surface).**
`Custom/` partials for `Gst.Element`, `Gst.Bin`, and in `GstSharp.Net.Base`
for `BaseSrc`, `PushSrc`, `BaseSink`, `BaseTransform`: protected
construction, `OnX` virtuals + trampolines + `ChainUpX` for the curated
vfunc set, `ClassConfig` with `SetMetadata` and `AddPadTemplate`
(mandatory for the Base classes, §5.5). Samples: a managed `PushSrc`
producing buffers and a managed `BaseSink` consuming them, run in AotSmoke.
Docs page derived from this design document.

**Stage 2a — generator-emitted vfunc surface (landed).**
`ClassStructEmitter` and `VfuncEmitter` behind the `"subclassable"` overlay
allowlist: generated `*ClassRaw` mirrors (transitive parent chain), a
generated per module `ClassStructRegistry` the ABI probes walk, generated
`OnX` / trampoline / chain-up members reusing `MarshalPlanner` in reverse,
the per-vfunc overlay keys of §7, and the census categories `class struct`
and `vfunc` with a `Virtuals` section in `girs/skip-report.md`. The
stage-1 hand-written mirrors and subclass partials were deleted in the same
change, and the sixteen curated `OnX`/`ChainUpX`/`XOverride` members of
stage 1 came out of the generator byte-identically — the package validation
baseline is what held that.

Fourteen classes are subclassable: `Gst.Element`, `Gst.Bin`,
`GstBase.BaseSrc`, `PushSrc`, `BaseSink`, `BaseTransform`, `Aggregator`,
`GstAudio.AudioBaseSink`, `AudioBaseSrc`, `AudioSink`, `AudioSrc`,
`AudioFilter`, and `GstVideo.VideoSink`, `VideoFilter`. §11 lists their
slots.

**Stage 2b — the rest of the allowlist and the instance-keyed callbacks
(landed).** `GstBase.BaseParse` and the four codec bases (`AudioDecoder`,
`AudioEncoder`, `VideoDecoder`, `VideoEncoder`) landed first, together with
the boxed borrow that un-skipped the six `set_info`-shaped slots. The
**instance-keyed callback** mechanism the pad functions need landed with
them: `gst_pad_set_chain_function_full` and its ten siblings take a callback
whose own C signature carries no closure argument — gstpad.c:4605 calls
`chainfunc (pad, parent, buffer)`, and the `user_data` the setter took stays
on the pad — so `Gst.Interop.InstanceKeyedCallbacks` files the delegate under
the pad and the storage slot of the pad the setter writes, and the
`GDestroyNotify` the same setter takes removes the entry again. Replacement
and `gst_pad_finalize` therefore release the state exactly when C says they
do, and the entry is only removed while the key still names the very handle
being released, because C installs the new function after notifying the old
one and holds no lock in between (gstpad.c:1820-1835, :772-791). The slot
names live in the `instanceKeyedCallbacks` overlay; `event` and `event_full`
share one slot, so a pad carries one of the two and the later call wins.

Three shapes of the callback path landed with the mechanism and are what
also un-skipped `gst_collect_pads_set_buffer_function` and
`gst_collect_pads_set_clip_function`, whose callbacks do carry a
`user_data`: a handle a callback is handed with `transfer full`, which the
trampoline scopes and releases when the handler returns; a handle the
handler fills in through a `GstBuffer**`, which the caller is given with one
added reference; and the in place buffer of `GstPadGetRangeFunction`, which
arrives borrowed and must be answered unchanged — a success with no buffer,
and a success with a buffer other than the one that was lent, are both
corrected to `GST_FLOW_ERROR` there, because gst_pad_get_range asserts the
identity and answers its own error without releasing what it handed over
(gstpad.c:5127). What a handler produces through a plain `out` is handed on
whatever it answered, because its caller reads the storage before the answer
(gstcollectpads.c:2170-2181), and a `GstCollectPadsBufferFunction` is called
with no data and no buffer once every pad has reached EOS
(gstcollectpads.c:1540), so both of those are nullable.

The analyzer that checks that an `OnX` override and the `XOverride`
declaration of the same type come in pairs is the `GST0003`/`GST0004` pair.

**Stage 3a — native-initiated construction and the two pad classes
(landed).** `IManagedSubclass<TSelf>` and the generic `DefineSubclass<TSelf>`
overload on every subclassable class, the `TypeRegistry.RegisterSubclass` entry
point behind it, and the fabrication rules of §5.4. The non generic
`DefineSubclass` was not retrofitted, so subclasses written before this keep
compiling and keep their old behaviour. `SubclassType.NewInstance` gained the
construction-property overload a `GstPad` needs, because `direction` is
construct only; `ObjectClassConfig` arrived as the base of `ClassConfig` (§5.5);
`Gst.Pad` and `GstBase.AggregatorPad` joined the allowlist, which is what
un-skipped `Aggregator::create_new_pad`. Thirty six classes are
subclassable, with thirty eight class struct mirrors and 249 slots.

**Stage 3b — properties, signals and interfaces (landed).** `g_param_spec_*`
construction (twenty `New` factories for the GObject kinds, plus the
`ParamSpecFraction` and `ParamSpecArray` of GStreamer), `ObjectClassConfig.InstallProperty` with the
`OnSetProperty`/`OnGetProperty` overrides, `AddSignal` over the dynamic signal
closure, and `g_type_add_interface_static` with `GstURIHandler` first. A
property a managed type installs cannot be written while the instance is being
built: GObject dispatches the write to the class that owns the property, and
the wrapper that would serve it does not exist yet, which is why
`NewInstance(properties)` refuses one.

Improvements during the implementation, each of them a refusal or a rule the
plan did not name:

* **Interfaces are a Define-time declaration only.** `g_type_add_interface_static`
  after `g_type_class_ref` is refused by GLib itself, so there is no
  `ClassConfig.AddInterface` and there never will be one (§5.7). An interface
  the *parent* implements is refused as well, which is stricter than GLib: it
  would hand the subclass a copy of the parent's slots and no way to chain up
  through them.
* **Property dispatch has no chain up, and construct properties are refused.**
  GObject dispatches a write to the class that owns the specification, so a
  managed slot is reached only for a property the managed type installed and
  there is nothing above it to call. A specification that asks for `CONSTRUCT`
  or `CONSTRUCT_ONLY` — or one that is neither readable nor writable, which
  GObject would only assert about — is refused before anything native runs.
* **`TrueHandled` requires a boolean return.** `g_signal_accumulator_true_handled`
  reads every answer with `g_value_get_boolean`, so a signal that answers
  anything else criticals on every handler and never stops; `AddSignal` refuses
  the combination instead.
* **An installed specification is held four times and the caller's wrapper is
  still theirs.** The install sinks it and GObject's pool takes a reference,
  and the runtime interns one long-lived wrapper so the property slots have
  something to hand out without leaking one per call. Disposing the wrapper the
  property was installed from leaves three references and changes nothing about
  the class.
* **Protocol lists are pinned once per type.** `gst_uri_handler_get_protocols`
  hands its array straight to the caller, so the vector can never be freed;
  `URIHandlerImplementation.For<TSelf>()` caches it per type, and a second call
  answers the same pointer rather than pinning another copy.
* **`set_uri` synthesises the error a refusal owes.** `gst_uri_handler_set_uri`
  makes none of its own and `gst_element_make_from_uri` reads the error of every
  candidate that refused, so a handler that answers `false` without a reason
  gets a `GST_URI_ERROR` written for it — and a wrapper that does not implement
  the interface at all is told apart from an instance that has no wrapper.
* **`GST0005`** reports an `IManagedSubclass<TSelf>.CreateWrapper` that throws
  its `SubclassCtorArgs` away, which is the one mistake in the fabrication path
  that compiles and then wraps the wrong instance.

**Stage 3c — GES custom sources (landed).** Seven classes of the editing
services joined the allowlist — `GES.TimelineElement`, `TrackElement`,
`Source`, `VideoSource`, `AudioSource`, `Clip` and `SourceClip` — which took
`GES.Container` in with them as a mirror. `GESClipClass::create_track_element`
is a slot the gir spells with a callback typedef rather than inline, and
pairing it with the virtual method of the same name is what turned it into
`OnCreateTrackElement`; the class structs behind these types carry unions, so
the mirrors gained a by-value union block. `GES.Asset.Extract<T>()` is the one
hand-written addition, because a managed track element may only be built
through an asset. It rests on stage 3a: GES constructs a managed type natively
whenever a clip is copied, split or pasted.

**Stage 3d — GES effects (landed).** Six more classes of the editing services
joined the allowlist — `GES.Operation`, `BaseEffect`, `Effect`, `OperationClip`,
`BaseEffectClip` and `EffectClip` — which brings the allowlist to thirty six
classes, thirty eight mirrors and 249 slots. Not one of those six declares a
slot of its own, so the stage is six mirrors and six registrations and no `OnX`
member at all: an override of a managed effect is declared through
`GES.TimelineElement`, `GES.TrackElement` or `GES.Clip`. That is also why the
stage is an overlay change and nothing else. `GESEffect`'s asset machinery keys
on the requested `GType` from end to end — `ges_asset_request` looks the type up
and builds the asset class for it (`ges-asset.c:363-389`), and
`ges_extractable_type_set_asset_type` walks up to the nearest ancestor that
declares one (`ges-extractable.c:282-298`) — so a managed effect type gets a
`GESEffectAsset` without asking for one. The transition classes stay out, and
will: the library only ever builds the native transition types
(`ges-transition-clip.c:359, 372`).

---

## 11. Using it

What ships is a **generated surface for an allowlist of thirty six base
classes**: `Gst.Element`, `Gst.Bin`, `Gst.Pad`, `Gst.Device`,
`Gst.DeviceProvider`, `Gst.Base.BaseSrc`, `PushSrc`,
`BaseSink`, `BaseTransform`, `BaseParse`, `Aggregator`, `AggregatorPad`,
`Gst.Audio.AudioBaseSink`, `AudioBaseSrc`, `AudioSink`, `AudioSrc`,
`AudioFilter`, `AudioDecoder`, `AudioEncoder`, `Gst.Video.VideoSink`,
`VideoFilter`, `VideoDecoder`, `VideoEncoder`, and, of the editing services,
`GES.TimelineElement`, `TrackElement`, `Source`, `VideoSource`, `AudioSource`,
`Clip`, `SourceClip`, `Operation`, `BaseEffect`, `Effect`, `OperationClip`,
`BaseEffectClip` and `EffectClip`. Each one carries four things — a
`DefineSubclass` that registers a managed type, a `DefineSubclass<TSelf>` that
also states how the wrapper of an instance native code created is built, a
`protected` constructor, and, per bound vfunc, an `OnX` virtual with a matching
`ChainUpX` and an `XOverride` declaration.

### A source in thirty lines

```csharp
using Gst;
using Gst.Base;
using Gst.GObject;

internal sealed class CounterSrc : PushSrc
{
    // Templates are built BEFORE the registration and only added inside it,
    // so this field has to be declared before the one below.
    private static readonly PadTemplate SrcTemplate = PadTemplate.New(
        "src", PadDirection.Src, PadPresence.Always, Caps.NewAny())!;

    private static readonly SubclassType Definition = DefineSubclass(
        "MyAppCounterSrc",          // the GType name, unique in the process
        ConfigureClass,             // runs inside class_init
        CreateOverride,             // one declaration per OnX override
        StartOverride);

    private int _produced;

    public CounterSrc() : base(Definition.NewInstance()) { }

    protected override bool OnStart() { _produced = 0; return ChainUpStart(); }

    protected override FlowReturn OnCreate(out Gst.Buffer? buffer)
    {
        if (_produced == 10) { buffer = null; return FlowReturn.Eos; }
        buffer = Gst.Buffer.NewMemdup([(byte)_produced++]);
        return FlowReturn.Ok;
    }

    private static void ConfigureClass(ClassConfig config)
    {
        config.SetMetadata("Counter source", "Source/Testing", "Counts up", "me");
        config.AddPadTemplate(SrcTemplate);
    }
}
```

`new CounterSrc()` is then an ordinary element: add it to a `Pipeline`, link it,
set the state. `GstSharp.Initialize()` (or `GstBase.Initialize()`) has to have
run before the registration, which happens the first time `Definition` is
touched.

### Letting GStreamer create the instances

A subclass that states how its wrapper is built implements
`IManagedSubclass<TSelf>` and registers through `DefineSubclass<TSelf>`. From
then on an instance GStreamer creates — through an element factory, or as the
pad of a base class — arrives as the managed type with its overrides running:

```csharp
internal sealed class CounterSrc : PushSrc, IManagedSubclass<CounterSrc>
{
    private static readonly SubclassType Definition = DefineSubclass<CounterSrc>(
        "MyAppCounterSrc", ConfigureClass, CreateOverride);

    public CounterSrc() : this(Definition.NewInstance()) { }

    private CounterSrc(SubclassCtorArgs args) : base(args) { }

    internal static GType RegisteredType => Definition.GType;

    // The implicit implementation of a static abstract member is public.
    public static CounterSrc CreateWrapper(SubclassCtorArgs args) => new(args);
}
```

`CreateWrapper` runs wherever GStreamer happens to create the instance —
a streaming thread, inside `g_object_new`, under GStreamer's own locks. **Hand
`args` to the constructor and do nothing else**: no property access, no pad
operation, no waiting. A `CreateWrapper` that builds a fresh instance instead
of wrapping the one it was given is caught at run time with an
`InvalidOperationException`; §5.4 has the whole rule set.

The same holds for the constructor it hands them to. The per-instance gate is
held for the whole call, so the field initialisers of the subclass — they run
before the `: base(args)` arguments are evaluated — and the body of the
`(SubclassCtorArgs)` constructor run inside it as well. Keep both empty:
**wrapping another instance of a managed type there is how two streaming
threads take the two gates in opposite orders.** Everything else belongs in the
parameterless constructor, after its `this(...)` call, or behind a lazy field.
`CounterSrc` above is the shape to copy — an empty body and no fields.

### An element other code can ask for by name

`gst_element_register` puts the type in the registry under a factory name, and
from there `ElementFactory.Make` — or a `gst_parse_launch` description, or
`playbin` — creates it:

```csharp
Element.Register(null, "mycountersrc", (uint)Rank.None, CounterSrc.RegisteredType);

using Element? made = ElementFactory.Make("mycountersrc", "counter");
// made is a CounterSrc.
```

**Register with `Rank.None` unless the element really is a decoder or a sink
that autoplugging should pick.** A non zero rank makes the type eligible for
`decodebin` and `playbin`, which construct it on their own streaming threads
whenever a stream matches — the managed type is then built without the
application asking for it, and everything the class does has to be ready for
that.

### A managed pad type

`Gst.Pad` and `GstBase.AggregatorPad` are subclassable, and both are classes
whose instances GStreamer builds: a `GstBaseSrc` creates its pad from the class
pad template during construction, and an aggregator creates a sink pad when one
is requested. A pad template built with `PadTemplate.NewWithGtype` is what says
which type to build, and `Aggregator.OnCreateNewPad` is what answers a
requested one:

```csharp
internal sealed class CounterPad : AggregatorPad, IManagedSubclass<CounterPad>
{
    private static readonly SubclassType Definition = DefineSubclass<CounterPad>(
        "MyAppCounterPad", null, FlushOverride);

    private CounterPad(SubclassCtorArgs args) : base(args) { }

    public static CounterPad CreateWrapper(SubclassCtorArgs args) => new(args);

    internal static CounterPad New(string name, PadTemplate templ) =>
        new(Definition.NewInstance(new Dictionary<string, object?>
        {
            ["name"] = name,
            ["direction"] = PadDirection.Sink,
            ["template"] = templ,
        }));
}
```

`GstAggregatorPad` fills neither `flush` nor `skip_buffer`, and the library
reads an empty `flush` as a successful flush — whose result it ignores anyway —
and an empty `skip_buffer` as "keep the buffer". `ChainUpFlush` and
`ChainUpSkipBuffer` answer exactly that below a managed pad type registered
directly on `GstAggregatorPad`, `FlowReturn.Ok` and `false`, instead of
throwing; below a native pad class that does fill the slot, the chain-up reaches
that implementation as usual.

The dictionary overload of `NewInstance` is not a convenience: `GstPad:direction`
is `CONSTRUCT_ONLY`, so it can only be given while the instance is being built.
The names are resolved against the class, and a name the class does not have, a
property that cannot be written and a property a managed type installed itself
are all refused with an `ArgumentException` — the last one because GObject
dispatches the write to the class that owns the property, whose wrapper does not
exist yet.

The class initialiser of a pad type is an `Action<ObjectClassConfig>?` rather
than an `Action<ClassConfig>?` (§5.5), and `null` is a legal value for it, as it
is for `Gst.Element` and `Gst.Bin`.

### A source for the editing services

A managed `GES.VideoSource` answers the element behind it from
`OnCreateSource`, and a managed `GES.SourceClip` builds that source from
`OnCreateTrackElement`. Six rules are particular to the editing services.

* **A child is built through an asset, never with `new`.** For a source or a
  clip the one supported spelling is
  `GES.Asset.Request(type.GType, null)!.Extract<T>()`; an effect type takes its
  bin description as the id instead, and for it a `null` id is fatal rather than
  merely wrong — see *An effect for the editing services* below. What
  `ges_asset_extract` adds over `g_object_new` is
  `ges_extractable_set_asset`, and that call is what gives a track element the
  `nleobject` behind it (`ges-asset.c:1588-1606`). A child built any other way
  is not merely second class: no track will take it, so a layer asked to add
  the clip removes the child again and answers `false`
  (`ges-layer.c:781-808`), and copying it — which is what splitting and
  pasting do — asserts inside the library and takes the process down
  (`ges-timeline-element.c:1675`). The clip itself needs an asset for the same
  reason; adding it to a layer requests one for it if it has none.
* **`OnCreateSource` has to answer an element.** A `null` answer — or an
  exception, which the trampoline turns into one — leaves the track element
  holding an nleobject it no longer owns: the library references that object
  while it is still floating, releases it again when the source has no top bin
  to give (`ges-track-element.c:1022`, `1066-1070`, `ges-source.c:205-208`),
  the composition then sinks the one reference that is left and frees the
  object when the element is removed, and `ges_track_element_dispose` releases
  it once more — a use-after-free the process rarely survives (GES 1.28.6).
  The binding guards the slot: a null answer is reported through the exception
  trap and an `identity` element is answered in its place, so nothing feeds
  the substitute, the source produces no data and the pipeline cannot preroll.
  The same holds for `GES.TrackElement.OnCreateElement`. Answer a real
  element, or do not declare the slot; and answer one that has no parent,
  because the library releases both the answer and the nleobject when the bin
  refuses it (`ges-track-element.c:1073-1078`). For a `GES.VideoSource` or a
  `GES.AudioSource` subclass no ancestor implements the slot: there is nothing
  below to chain up to, and `ChainUpCreateSource` throws.
* **Everything runs on the application thread.** The editing services assert
  the thread a timeline and its tracks were created on, and every slot of
  these seven classes is called synchronously inside the call that changed the
  timeline. The exception is `GES.Source.OnSelectPad`, which is also called
  from the thread that emits `pad-added` on the sub element — a streaming
  thread for a source that adds pads dynamically.
* **`OnSetMaxDuration` sees a half-built instance.** `max-duration` is a
  `CONSTRUCT` property and is written inside `g_object_new`, before the name
  is, so this one override — and only this one — runs on an instance whose
  `Name` is still `null`. The wrapper is fabricated by that dispatch (§5.4).
* **Copied state belongs in an installed property.**
  `ges_timeline_element_copy` copies every readable and writable property of
  the class that is neither construct-only nor `parent`, `timeline` or `name`
  before it hands the copy back, the ones a managed type installed (§5.5)
  included. That is how state reaches the clip a split produced, and it is
  still the recommended carrier.
* **`OnDeepCopy` is for the state that lives outside properties.** The slot
  runs after those properties were copied, so an override chains up first and
  then copies whatever a property does not hold. The `copy` it is handed is a
  fresh instance of the same managed type, and it is **not** an ordinary
  borrowed object: the base class created it, it is still floating, and the
  caller drops that reference without ever sinking it. The wrapper settles
  nothing: it references the copy the way any fabricated wrapper does and
  leaves the caller's floating reference the caller's. The three must-nots
  follow — do not add the copy to a container or a layer, do not paste it, and
  do not keep its wrapper beyond the call, which only defers the copy's
  finalize. A subclass
  defined with the non-generic `DefineSubclass`, which registers no wrapper
  factory, gets no `OnDeepCopy` call at all: the copy has no wrapper to
  fabricate, and the base class makes the copy alone.
* **The class data fields are inherited, not configured.** The mirrors lay the
  unions of these class structs out by value, but the data fields of the class
  structs, in the unions and beside them — `nleobject_factorytype`,
  `default_track_type`, `disable_scale_in_compositor` — are layout only and no
  facade sets them. A direct subclass of
  `GES.Source` therefore inherits `nlesource` as its factory type and
  overrides `OnCreateElement`; `needs_converters`, `get_natural_size` and
  `create_filters` have no virtual method in the gir and stay opaque, so a
  managed `GES.VideoSource` gets the natural size of no source at all, which
  is what the library does when the slot is `NULL`.

### An effect for the editing services

A managed effect is a subclass of `GES.Effect`, of `GES.BaseEffect` or of
`GES.Operation`, and the clip that carries one is a subclass of
`GES.BaseEffectClip`, of `GES.EffectClip` or of `GES.OperationClip`. None of the
six declares a slot: what an effect overrides belongs to `GES.TrackElement`, to
`GES.TimelineElement` or — for a clip — to `GES.Clip` and
`GES.Container.UngroupOverride`. Ten rules are particular to them.

* **Built through an asset whose id is the description.** The spelling is
  `GES.Asset.Request(type.GType, "video <description>")!.Extract<T>()`. The id is
  never `null`: `GESEffectAsset` reads it with no check at all and the process
  would die on the dereference (`ges-effect-asset.c:390-391`), so the binding
  refuses it first — `GES.Asset.Request`, `GES.Asset.RequestAsync` and
  `GES.Asset.NeedsReload` throw `ArgumentException` for a `null` id on a
  `GESEffect` type. Always give it the
  `audio ` or `video ` prefix, because without one the track type is guessed from
  the elements named and falls back to video (`:419-437`). And the description
  has to parse with installed elements even when `OnCreateElement` builds
  something else entirely, because `check_id` instantiates it on every request
  (`:405`, `ges-asset.c:1263`). `Effect.New` and `EffectClip.New` are no route to
  a managed type: both hardcode the native one (`ges-effect.c:382-403`,
  `ges-effect-clip.c:267-285`).
* **Never `new`.** An assetless `GES.Effect` subtype added to a clip as a top
  effect would take the process down: the add path reads the bin description of
  the asset that is not there (`ges-clip.c:1786-1790`). The remove path guards
  against it; the add path does not. The binding does, before the call:
  `GES.Clip.AddTopEffect` and `GES.Container.Add` throw
  `InvalidOperationException` for a `GESEffect` with no asset that a clip whose
  class can add effects would take as a top effect. Nothing else is refused —
  an effect the clip created itself is a core child and takes another branch,
  and a direct `GES.BaseEffect` subtype never reaches the read, because the
  branch is guarded by `GES_IS_EFFECT`.
* **`IManagedSubclass<TSelf>` and the generic `DefineSubclass<TSelf>`.** The
  library copies an effect natively when a clip is added to more than one track,
  split or pasted (`ges-clip.c:2385-2407`), so the wrapper of a copy is
  fabricated rather than asked for, and a managed effect defined without the
  wrapper factory loses its overrides on every copy.
* **`OnCreateElement` is optional on `GES.Effect` and needed below it.**
  `GESEffect` implements the slot and builds the description
  (`ges-effect.c:310-365`), so a subclass that wants that element declares
  nothing. A direct `GES.BaseEffect` or `GES.Operation` subclass has no
  implementation anywhere below it: `ChainUpCreateElement` throws there, and a
  subclass that declares nothing at all is not a crash but an `nleoperation` with
  nothing inside it — the library guards the `NULL` slot
  (`ges-track-element.c:1024`) and the result passes no data. Such a subclass
  also has no description to take a track type from, so it sets one, preferably
  once on the asset — `((GES.TrackElementAsset)asset).SetTrackType(...)`, which
  `set_asset` copies into every instance whose own is still unknown, the copies
  native code extracts included (`ges-track-element.c:286-290`) — and its asset
  id may be `null`, because it parses nothing. An override that wants the
  properties of its element reachable as child properties calls
  `AddChildrenProps` itself: the inherited slot is what would otherwise do it
  (`ges-effect.c:338`).
* **Ownership after `AddTopEffect`.** `Extract<T>()` sinks the floating instance
  into the wrapper, and `ges_container_add` takes a reference of its own
  (`ges-container.c:733`), so the wrapper and the clip hold one each. Disposing
  the wrapper leaves the effect in the clip with its slots chaining up from then
  on — `set_parent` included, whose chain-up is the answer the library gives
  itself (see *The vfuncs that are bound* below), so the effect can still be
  removed afterwards. The same holds for an effect answered from `OnCreateTrackElement`, which is
  a *core* child rather than a top effect because the clip stamps it with its own
  asset (`ges-clip.c:2785-2789`, `:1697-1700`).
* **`SetPropertyOverride` cannot shadow `bin-description`.** GObject dispatches a
  property to the class that owns it (glib `gobject.c:2188-2191`), so a managed
  class sees writes of the properties it installed and of nothing else. Child
  property writes still pass the veto the clip puts on them
  (`ges-base-effect.c:112-131`), as long as an `OnSetChildPropertyFull` override
  chains up.
* **Threads.** Every slot runs synchronously on the thread that owns the
  timeline, the extraction of an effect included. The element an override answers
  runs on streaming threads like any other element.
* **Clips.** A managed `GES.BaseEffectClip` answers its effects from
  `OnCreateTrackElement` and refuses a time effect as a child
  (`ges-base-effect-clip.c:57-79`). A direct `GES.OperationClip` subclass cannot
  take top effects at all: `can_add_effects` is a class data field and nothing
  configures it. A `GES.EffectClip` subtype is requested with the id
  `"audio <description> ||video <description>"`, either half of which may be
  absent (`ges-effect-clip.c:68-105`); **no space may follow the bars**, because
  the half after them is split on its first space and an empty first token
  leaves the half typeless and silently dropped
  (`ges-effect-asset.c:390-397`), which is why the library writes it without one
  itself (`ges-effect-clip.c:122-124`). It keeps the native `GESEffect` child
  unless it overrides `OnCreateTrackElement`, accepts `""` as "no description, no
  child", and — like every `GESEffect` subtype — would take the process down on a
  `null` id, this time in the hash of the asset key (`ges-asset.c:752-766`); the
  same `ArgumentException` refuses it first, so `""` is the emptiest id there is.
* **A time effect is made in `OnCreateElement`.** The override builds the
  element, calls `AddChildrenProps(element, ...)`, then
  `RegisterTimeProperty("<child property>")`, then
  `SetTimeTranslationFuncs(...)`, and returns the element — the order
  `ges_effect_create_element` uses itself (`ges-effect.c:338-355`). Both calls
  need an effect with no parent and no internal source
  (`ges-base-effect.c:217-223`, `:304-311`), and inside the override both hold:
  `set_asset` runs the slot once per instance (`ges-track-element.c:295`,
  `:1008-1009`, `:1026-1028`) before anything can add the effect, and
  `constructed` has already reset `has-internal-source` to the class default,
  FALSE for every operation (`:330-333`; only `GESSource` defaults to TRUE,
  `ges-source.c:332`).
  - *Why there and not after `Extract<T>()`.* A copy — a split, a paste, a
    second track — is a fresh extraction (`ges-timeline-element.c:1676`) that
    runs the slot again and carries no registration and no functions, which
    are private to the instance (`ges-base-effect.c:104-111`); and a clip
    listens to a time property only if the effect was a time effect when it
    was added (`ges-clip.c:2041-2043`).
  - *The functions are static*, or lambdas that capture nothing: they read
    the `effect` argument, which is the interned wrapper (cast it to the
    subclass). An instance method roots the wrapper through the functions
    until the effect is disposed explicitly, and the functions outlive a
    disposed wrapper: they are native state (`ges-base-effect.c:144-145`) and
    then see a re-fabricated wrapper with default state (§8).
  - *What the clip does with it.* The two `Clip.Get*TimeFrom*Time` conversions
    apply the functions (`ges-clip.c:4127-4134`, `:4271-4278`). `DurationLimit`
    is the core child's `max-duration - in-point` pushed through sink-to-source
    (`:393-395`, `:478`), and the clip trims itself to it (`:561-576`). A write
    of a registered property is vetoed only when the timeline tree refuses the
    shorter clip (`:1255-1290`, `:591-606`). `None` from a function means "no
    limit" for that track's limit and "cannot convert" in the conversions. A
    time effect is a top effect of a source clip only; `BaseEffectClip`
    refuses it (`ges-base-effect-clip.c:57-67`).
  - *The video shape on 1.28.* On the video track, answer a bin that ends in a
    `capsfilter` named `___ges__effectcapsfilter`, for example
    `Gst.Global.ParseBinFromDescription("videorate ! capsfilter name=___ges__effectcapsfilter", true)`.
    It matches what the library builds for its own video effects in 1.28
    (`ges-effect-asset.c:249`), and the frame positioner of 1.28 looks the
    capsfilter up by that name on the first time effect of the track
    (`gstframepositioner.c:394-401` via `ges-clip.c:1932-1955`). Without it
    a bare element costs one GLib critical and one `GST_ERROR` per lookup,
    a bin without that name the `GST_ERROR` alone; neither crashes. The name
    is an upstream internal; releases before 1.28 (the 1.24 floor included)
    have neither the builder nor the lookup. Blacklist `capsfilter` in
    `AddChildrenProps` so that its `caps` is no child property on releases
    before 1.28, which lack the `___ges__` name skip
    (`ges-track-element.c:1183`).
  - *Too late.* Once the effect has a parent, `SetTimeTranslationFuncs`
    answers `false`; `RegisterTimeProperty` is generated and lets the C's
    critical through (`ges-base-effect.c:221`).
  - *Exceptions.* One thrown by `OnCreateElement` substitutes an `identity`
    and skips the registration, so the effect is then silently not a time
    effect; one thrown by a function is reported and answered with the
    identity, as `BaseEffectTimeTranslationFunc` documents.
* **Limits.** There is no rate-property registration:
  `ges_effect_class_register_rate_property` is unbound, so there is no
  class-level time effect — a description naming `pitch`, `videorate` or
  `scaletempo` works through the inherited slot. A `GES.Effect` subtype that
  chains up with such a description is a time effect already, because the
  inherited slot reads the native class's list whatever the instance type
  (`ges-effect.c:341-355`); `SetTimeTranslationFuncs` after the chain-up
  replaces the native functions, while `RegisterTimeProperty` on the same
  property is refused as already registered (`ges-base-effect.c:228-235`).
  Every other effect becomes one in `OnCreateElement`, as the previous rule
  describes.
  The transition classes — `Transition`, `VideoTransition`, `AudioTransition`,
  `BaseTransitionClip` and `TransitionClip` — are not subclassable and will not
  be: the library only ever builds the native transition types
  (`ges-transition-clip.c:359, 372`).

### The rules the surface enforces

* **Declaring and overriding are two statements of the same fact.** Only
  declared slots are patched, because GStreamer reads slot *presence* (§4.2);
  `PushSrc.CreateOverride` is what says "this element produces its own
  buffers", `BaseTransform.TransformIpOverride` what says "this element
  rewrites buffers in place". A declaration without an override costs a managed
  transition that chains up — harmless except on those presence-sensitive
  slots. An override without a declaration is never called. `GST0003` reports an
  override without a declaration and `GST0004` a declaration without an
  override.
* **A slot belongs to the class that hands it out.** Passing
  `BaseSink.RenderOverride` to `PushSrc.DefineSubclass` is refused: the offset
  only means anything inside `GstBaseSinkClass`.
* **Pad templates are mandatory for every base that creates pads in its
  instance init** (`Gst.Bin` needs none) — `src`
  for `BaseSrc`, `PushSrc`, `Aggregator`, `AudioBaseSrc` and `AudioSrc`,
  `sink` for `BaseSink`, `AudioBaseSink`, `AudioSink` and `VideoSink`, both
  for `BaseTransform`, `AudioFilter`, `VideoFilter`, `BaseParse`,
  `AudioDecoder`, `AudioEncoder`, `VideoDecoder` and `VideoEncoder` — because
  their
  instance init creates the pads from them. The check runs at the end of
  `class_init`, so a missing template surfaces from `DefineSubclass` as a class
  initialiser that failed — the type name stays taken, as it does for every
  static `GType` — rather than letting `g_object_new` produce a half built
  element.
* **Build pad templates outside `class_init`.** It runs under the GObject type
  lock, and creating a wrapper there would take the interning lock of the
  binding under it — the reverse of the order every other path uses (§9,
  risk 2). `ClassConfig` therefore only adds templates that already exist.
* **Mini objects follow the C annotation.** A `transfer none` parameter — the
  buffer of `OnRender`, the caps of `OnSetCaps`, the buffer of `OnTransformIp`
  — is *borrowed*: the wrapper takes no reference and is released when the
  override returns, so keeping one means copying it. That is also what keeps
  the buffer of `OnTransformIp` writable, which a reference of our own would
  not. A `transfer full` parameter — the message of `Bin.OnHandleMessage` — is
  owned by the override, and chaining up passes it on.
* **An in/out mini object that is owned both ways is the third form.** The
  buffer of `AudioEncoder.OnPrePush` and `AudioDecoder.OnPrePush` reaches the
  override as a `ref Gst.Buffer?` that is
  `transfer full` in *and* out: the reference the caller held is handed to the
  override, and whatever the override leaves in the handle is handed back.
  Leaving it alone hands the very buffer on, assigning another one releases
  the first, and setting it to `null` drops the buffer. An override that
  throws is the fourth case: the trap answers `FlowReturn.Error`, the handle
  is cleared and the buffer is released, so nothing is leaked and the caller
  is never left holding a pointer the override did not hand over.
* **A boxed value lent to a slot is borrowed for the call and no longer.** The
  `GstAudioInfo` of `AudioFilter.OnSetup`, the `GstVideoInfo` of
  `VideoFilter.OnSetInfo` and `VideoSink.OnSetInfo`, the `GstSegment` of
  `BaseSrc.OnDoSeek` and `OnPrepareSeekSegment`, and the frames of
  `BaseParse.OnHandleFrame` all wrap the caller's value directly rather than a
  copy, which is what makes an override's writes land where the caller reads
  them. The codec classes lend the same way: the `VideoCodecState` of
  `VideoDecoder.OnSetFormat` and `VideoEncoder.OnSetFormat`, the
  `VideoCodecFrame` of `VideoEncoder.OnPrePush`, the `OnTransformMeta` of both
  video codecs and `VideoDecoder.OnParse`, the `AudioInfo` of
  `AudioEncoder.OnSetFormat`, and the `BaseParseFrame` of
  `BaseParse.OnPrePushFrame`. The wrapper is detached when the trampoline
  returns: keeping it and
  reading through it afterwards throws `ObjectDisposedException`. Whatever has
  to outlive the call is read out during it, or kept through `Copy()`, which
  for the reference counted `VideoCodecFrame` and `VideoCodecState` hands back
  a wrapper holding its own reference to the same value.
* **Exceptions never reach a native frame.** Each slot answers its documented
  error value and reports the exception through
  `GstSharp.UnhandledCallbackException`: `StateChangeReturn.Failure` for
  `OnChangeState`, `FlowReturn.Error` for `OnCreate`, `OnRender`, `OnPreroll`
  and `OnTransformIp`, `false` for the lifecycle and caps slots, and a dropped
  message for `OnHandleMessage`. The chain-up does not run afterwards. Two
  slots answer something other than the zero of their type, because their
  caller reads more into it than a failure: `AudioSink.OnWrite` answers `-1`
  and `AudioSrc.OnRead` the whole range of its unsigned answer, both of which
  the thread of the ring buffer reads as the error it is, while a zero would
  make it ask for the same block again.
* **A parser's skip size is never negative, and never follows a finished frame.**
  `BaseParse.OnHandleFrame` answers how many bytes to skip through
  `skipsize`: zero for "nothing to
  skip", which together with no finished frame asks for more data, and a
  positive count to drop that many bytes and resynchronise. A negative value
  has no meaning: before GStreamer 1.28.9, and on the 1.29.1 and 1.29.2
  development releases, one that comes with `FlowReturn.Ok` (or `NotLinked`
  when pushed) and no finished frame makes the base class call the slot again
  for ever, and from 1.28.9 on, those two releases aside, the base class
  asserts on one whatever the override answered (`gstbaseparse.c:2337` at
  1.28.9), which takes the process down on a build with assertions enabled.
  The binding refuses it on every version: the trampoline reports an
  `InvalidOperationException` through the exception trap, leaves the skip size
  at the zero the base class preset and answers `FlowReturn.Error` in place of
  whatever the override answered, so the stream fails with an error on the
  bus. Finishing a frame and skipping in the same call is refused the same
  way. The base class does one or the other per call and asserts on both on
  every version (`gstbaseparse.c:2335` at 1.28), whatever the override
  answered. What it compares is a private count of the input `FinishFrame`
  consumed since the call began, so the binding keeps that count's shadow: a
  `FinishFrame` with a size above zero marks the call, and a positive
  `skipsize` out of a marked call is reported as an
  `InvalidOperationException`, the skip size stays at zero and the slot
  answers `FlowReturn.Error`. The frames finished in that call have already
  gone downstream and their input stays consumed; only the skip is lost, with
  the stream. To do both, finish with a skip size of zero and answer the skip
  in the next call - the base class comes back at once while input is left -
  or skip first and finish afterwards. One case is refused that C would let
  through: a `FinishFrame` asking for more than the parser holds fails with a
  critical and consumes nothing, yet marks the call, because the binding
  cannot see why the call failed. A call may also end with nothing skipped
  and nothing consumed while the frame it was handed has lost its buffer:
  `FinishFrame` with a size of zero and an output buffer set, `PushFrame` on
  that frame, or an exception thrown after a frame was finished, which leaves
  the skip size at zero. From GStreamer 1.28.9 the base class treats that as
  a request for more data (`gstbaseparse.c:2397` at 1.28.9). Before 1.28.9 -
  every 1.24 and 1.26 release included - and on the 1.29.1 and 1.29.2
  development releases, which predate the fix, it reads the missing buffer and
  the process dies (`:2332` at 1.24.2, `:2393` at 1.28.6, `:2390` at 1.29.2).
  On those versions the
  binding stores an empty buffer in the frame when `OnHandleFrame` ends,
  however it ends, so the outcome is the one of 1.28.9 everywhere. Nothing is
  refused and no parser has to change.
* **Three shapes that crashed the editing services are refused before the
  call.** A `null` asset id for a `GESEffect` or a `GESEffectClip` type throws
  `ArgumentException` out of `GES.Asset.Request`, `GES.Asset.RequestAsync` and
  `GES.Asset.NeedsReload`, and an asset-less `GESEffect` that would become a top
  effect throws `InvalidOperationException` out of `GES.Clip.AddTopEffect` and
  `GES.Container.Add`. The three rules above under *An effect for the editing
  services* say why the library cannot be asked; the refusals are the rules made
  into exceptions. All three also refuse a `null` id for the types that carry a
  URI or a transition nickname, and for `GESSourceClip` itself — never for one
  of its subclasses, managed ones included — because those crash the library
  just as surely; `GES.Asset.RequestAsync` refuses `GESFormatter` and
  `GESTimeline` on top, having a second, unnormalised use of the id that the
  synchronous request does not. `docs/gio-async.md` section 8 lists all ten.

### The vfuncs that are bound

One row per class, in the order the class struct lays the slots out. A slot
a class inherits is overridden through the base class that declares it, so a
managed `VideoSink` overrides `render` through `BaseSink.RenderOverride` and
`show_frame` through `VideoSink.ShowFrameOverride`.

| Base | Slots |
| --- | --- |
| `Gst.Element` | `request_new_pad`, `release_pad`, `get_state`, `set_state`, `change_state`, `state_changed`, `set_bus`, `provide_clock`, `set_clock`, `send_event`, `query`, `post_message`, `set_context` |
| `Gst.Bin` | `add_element`, `remove_element`, `handle_message`, `do_latency` |
| `Gst.Pad` | `linked`, `unlinked` |
| `Gst.DeviceProvider` | `start`, `stop`, `probe` (hand-written) |
| `Gst.Base.BaseSrc` | `get_caps`, `negotiate`, `fixate`, `set_caps`, `decide_allocation`, `start`, `stop`, `get_times`, `get_size`, `is_seekable`, `prepare_seek_segment`, `do_seek`, `unlock`, `unlock_stop`, `query`, `event`, `create`, `alloc`, `fill` |
| `Gst.Base.PushSrc` | `create`, `alloc`, `fill` |
| `Gst.Base.BaseSink` | `get_caps`, `set_caps`, `fixate`, `activate_pull`, `get_times`, `propose_allocation`, `start`, `stop`, `unlock`, `unlock_stop`, `query`, `event`, `wait_event`, `prepare`, `prepare_list`, `preroll`, `render`, `render_list` |
| `Gst.Base.BaseTransform` | `transform_caps`, `fixate_caps`, `accept_caps`, `set_caps`, `query`, `decide_allocation`, `filter_meta`, `propose_allocation`, `transform_size`, `get_unit_size`, `start`, `stop`, `sink_event`, `src_event`, `prepare_output_buffer`, `copy_metadata`, `transform_meta`, `before_transform`, `transform`, `transform_ip`, `submit_input_buffer`, `generate_output` |
| `Gst.Base.BaseParse` | `start`, `stop`, `set_sink_caps`, `handle_frame`, `pre_push_frame`, `convert`, `sink_event`, `src_event`, `get_sink_caps`, `detect`, `sink_query`, `src_query` |
| `Gst.Base.Aggregator` | `flush`, `clip`, `finish_buffer`, `sink_event`, `sink_query`, `src_event`, `src_query`, `src_activate`, `aggregate`, `stop`, `start`, `get_next_time`, `update_src_caps`, `fixate_src_caps`, `negotiated_src_caps`, `decide_allocation`, `propose_allocation`, `negotiate`, `sink_event_pre_queue`, `sink_query_pre_queue`, `finish_buffer_list`, `peek_next_sample` |
| `Gst.Base.AggregatorPad` | `flush`, `skip_buffer` |
| `Gst.Audio.AudioBaseSink` | `create_ringbuffer`, `payload` |
| `Gst.Audio.AudioBaseSrc` | `create_ringbuffer` |
| `Gst.Audio.AudioSink` | `open`, `prepare`, `unprepare`, `close`, `write`, `delay`, `reset`, `pause`, `resume`, `stop` (as `OnStopDevice`) |
| `Gst.Audio.AudioSrc` | `open`, `prepare`, `unprepare`, `close`, `read`, `delay`, `reset` |
| `Gst.Audio.AudioFilter` | `setup` |
| `Gst.Audio.AudioDecoder` | `start`, `stop`, `set_format`, `parse`, `handle_frame`, `flush`, `pre_push`, `sink_event`, `src_event`, `open`, `close`, `negotiate`, `decide_allocation`, `propose_allocation`, `sink_query`, `src_query`, `getcaps`, `transform_meta` |
| `Gst.Audio.AudioEncoder` | `start`, `stop`, `set_format`, `handle_frame`, `flush`, `pre_push`, `sink_event`, `src_event`, `getcaps`, `open`, `close`, `negotiate`, `decide_allocation`, `propose_allocation`, `transform_meta`, `sink_query`, `src_query` |
| `Gst.Video.VideoSink` | `show_frame`, `set_info` |
| `Gst.Video.VideoFilter` | `set_info`, `transform_frame`, `transform_frame_ip` |
| `Gst.Video.VideoDecoder` | `open`, `close`, `start`, `stop`, `parse`, `set_format`, `reset`, `finish`, `handle_frame`, `sink_event`, `src_event`, `negotiate`, `decide_allocation`, `propose_allocation`, `flush`, `sink_query`, `src_query`, `getcaps`, `drain`, `transform_meta`, `handle_missing_data` |
| `Gst.Video.VideoEncoder` | `open`, `close`, `start`, `stop`, `set_format`, `handle_frame`, `reset`, `finish`, `pre_push`, `getcaps`, `sink_event`, `src_event`, `negotiate`, `decide_allocation`, `propose_allocation`, `flush`, `sink_query`, `src_query`, `transform_meta` |
| `GES.TimelineElement` | `set_parent`, `set_start`, `set_inpoint`, `set_duration`, `set_max_duration`, `set_priority`, `ripple`, `ripple_end`, `roll_start`, `roll_end`, `trim`, `deep_copy`, `paste`, `list_children_properties`, `lookup_child`, `get_track_types`, `set_child_property`, `set_child_property_full`, `get_layer_priority`, `get_natural_framerate` |
| `GES.TrackElement` | `create_gnl_object`, `create_element`, `active_changed`, `changed` |
| `GES.Source` | `select_pad`, `create_source` |
| `GES.Clip` | `create_track_element` |

The six effect classes of the editing services — `GES.Operation`, `BaseEffect`,
`Effect`, `OperationClip`, `BaseEffectClip` and `EffectClip` — have no row of
their own because they declare no slot: they are bases a managed type may stand
on, and what one of them overrides is declared through `GES.TimelineElement`,
`GES.TrackElement`, `GES.Clip` or `Container.UngroupOverride`.

`set_parent` has no native implementation to chain up into anywhere but the video
source family (only that family fills it: `ges-video-source.c:261` and
`ges-video-test-source.c:172` are the two assignments in the
library), and is still safe to chain up because the fallback of the C is a plain
value: `ges_timeline_element_set_parent` guards an empty slot,
adopts the parent and answers `TRUE` (`ges-timeline-element.c:995-1000`), so
`ChainUpSetParent` answers `true` below every other class — a managed effect,
clip, source clip or audio source — which is the library's own answer rather
than an invented one. An override that refuses instead is not a rollback: the
container ignores the refusal when a child is removed (`ges-container.c:127-130`)
and the element keeps a parent pointer it no longer has a parent for.

The lifecycle slots of `BaseParse` (`start`, `stop`, `set_sink_caps`),
`AudioDecoder` (`open`, `close`, `start`, `stop`, `set_format`), `AudioEncoder`
(`open`, `close`, `start`, `stop` — not `set_format`, which
`gst_audio_encoder_sink_setcaps` refuses with `g_return_val_if_fail` and which
`DefineSubclass` therefore requires, see *Slots a subclass has to declare*),
`AudioFilter.setup`, `VideoDecoder`
(`open`, `close`, `start`, `stop`, `set_format`, `flush`, `reset`, `finish`,
`drain`), `VideoEncoder` (`open`, `close`, `start`, `stop`, `set_format`,
`flush`, `reset`, `finish`, `pre_push`), `VideoFilter.set_info`,
`VideoSink.set_info`, `GES.Source.select_pad` and `BaseTransform.filter_meta`
are empty in their base class as well, and the library reads an empty one as
`TRUE`, as `GST_FLOW_OK`, or — for `filter_meta` — as removing the metadata
from the allocation query; the `ChainUpX` members of these slots answer
exactly that instead of throwing (the readings are in `gstbaseparse.c`,
`gstaudiodecoder.c`, `gstaudioencoder.c`, `gstaudiofilter.c`,
`gstvideodecoder.c`, `gstvideoencoder.c`, `gstvideofilter.c`, `gstvideosink.c`,
`ges-source.c` and `gstbasetransform.c`; the line of each is cited beside the
slot's `vfuncDocNotes` entry). Three of them are readings of a different
kind: `VideoDecoder.flush`, `VideoDecoder.reset` and `VideoEncoder.reset` are
called bare by the base class with their answer discarded, so the `true` a
chain-up answers there means "nothing below the override refused" rather than
a value the C ever holds; and `VideoDecoder.drain` carries a callout of its
own — declaring `DrainOverride` replaces the fallback `gst_video_decoder_flush_parse`
takes in reverse playback, which calls `finish` only when the drain slot is
empty, so an override that relied on that fallback has to call `OnFinish`
itself.

`GES.TimelineElement.get_layer_priority` is empty in its base class too, and
the library answers the element's own `priority` for it
(`ges-timeline-element.c:2439-2440`), so `ChainUpGetLayerPriority` answers
`Priority` directly below `TimelineElement`; below a clip or a track element it
runs the C implementation those classes install (`ges-clip.c:2678`,
`ges-track-element.c:493`), which answers the layer's priority or
`GES_TIMELINE_ELEMENT_NO_LAYER_PRIORITY`.

The five edit slots — `ripple`, `ripple_end`, `roll_start`, `roll_end` and
`trim` — are empty on every class of the editing services as well, but an empty
one of those is a dispatch rather than a value: the caller falls through to
`ges_timeline_element_edit` instead of answering something
(`ges-timeline-element.c:1514-1518`). There is nothing for a chain-up to answer
there, so `ChainUpRipple` and its four siblings keep throwing, and an override of
one of those slots does the editing itself.

`Aggregator::create_new_pad` is bound as well, and is what a managed sink pad
type is answered from. Seven slots of the GStreamer classes above carry no
`OnX` member: they are the signal class closures of `Element` and
`Bin`, which the base library never calls through the class pointer —
subscribing to the signal is the same hook. Three slots of the editing
services classes above are left out as well: the two dead `TrackElement` twins
of the child property slots and `Clip::create_track_elements`.
`girs/skip-report.md` lists all of them with their reason.

`GES.Container::ungroup` is bound by hand too, in
`src/GstSharp.Net.GES/Custom/Container.cs`, although `GES.Container` is not one
of the bases above: a managed clip declares `Container.UngroupOverride` through
`GES.Clip.DefineSubclass` and the other clip bases, which is where a managed
type may stand. `GES.Container` itself cannot be registered against.

`TimelineElement::set_child_property_full`, `DeviceProvider::probe` and
`Container::ungroup` are the three slots whose members are written by hand.
`set_child_property_full` lives in
`src/GstSharp.Net.GES/Custom/TimelineElement.cs`: it carries a `GError**`,
which the generator refuses, so `OnSetChildPropertyFull` reports a refusal
through an `out GException?` the way `SetUri` does, and the trampoline writes
that error only where GLib allows one to be written — the pointer may be
`NULL`, and the loop that walks the children shares one across them, so an
error that is already there is left alone. **Installing it takes over every
child property write**: GES only reaches `set_child_property` through the
default implementation of this slot, so an override that does not chain up
stops `OnSetChildProperty` from running. The base implementation chains up.

The shape is the one of `SetUri`, the policy is not: nothing is synthesised
here, so a refusal that carries no reason stays one, a thrown `GException` is
reported through the exception trap and forwarded as the reason of the refusal
under the same write rule, and any other exception is reported and leaves the
error of the caller untouched. That is legal because callers in the editing
services guard the pointer before they read it, where
`gst_element_make_from_uri` dereferences it unconditionally.

`DeviceProvider::probe` lives in `src/GstSharp.Net/Custom/DeviceProvider.cs` and
`Container::ungroup` in `src/GstSharp.Net.GES/Custom/Container.cs`. Both answer
a `GList` the caller takes over together with one reference per element, a shape
the reverse planner has no bucket for, so `OnProbe()` and `OnUngroup(bool)` take
and answer an `IReadOnlyList<T>` and the trampoline builds the list: every
answered object keeps the reference its wrapper owns and gets one more for the
caller, an empty answer crosses as `NULL`, and a null entry is refused before
anything has been referenced.

`AudioSink::stop` is the one slot whose managed name is not the one its gir
name derives. It shares that name with the `stop` of `BaseSink` and answers
nothing where that one answers a `bool`, so no single managed name can carry
both; the `rename` overlay gives it `StopDevice`, and the three members it
carries are `OnStopDevice`, `ChainUpStopDevice` and `StopDeviceOverride`.

`Gst.Pad`'s two slots are signal class closures too, and mechanically they are
no different: `linked` and `unlinked` are declared with `g_signal_new (...,
G_STRUCT_OFFSET (GstPadClass, linked), ...)` and reached by `g_signal_emit`,
which is the same `G_STRUCT_OFFSET` construction `Element::pad_added` uses and
the same emission that reads it. Subscribing to `Pad::linked` is therefore an
equivalent hook, as it is for `Element`. They are bound anyway because they are
the only two slots `GstPadClass` has, and a pad type has to be on the
subclassing allowlist for a base class to be able to build one from a managed
template at all.

### The child property slots of a timeline element

`list_children_properties`, `lookup_child` and `set_child_property` are the
three slots that carry a `GParamSpec`, and the ownership of one is the whole
difference between them. A `ParamSpec` wrapper owns exactly one reference and
has **no finalizer**, so nothing gives that reference back later: every rule
here is about who disposes.

* **Borrowed is call-scoped.** The `pspec` `OnSetChildProperty` is handed is
  wrapped for the duration of the call and disposed when the override returns.
  Keep nothing beyond the call; `ParamSpec.FromNative(pspec.Handle,
  Transfer.None)` is a wrapper of your own if a specification has to outlive
  it. The `value` beside it is a `ValueView` over storage the caller of the
  slot owns — a `ref struct` the compiler keeps from escaping — and it may hold
  a **string** for a specification of another type, because the by-name setters
  go through `gst_util_set_object_arg` (`ges-timeline-element.c:204-212`): read
  `value.Type` before a typed getter, or chain up, which handles that case.
  `self` may be the element that *owns* an inherited child property rather than
  the one the public call named (`ges-timeline-element.c:821-823`).
* **Produced and returned are consumed.** The specifications an override leaves
  in the `pspec` of `OnLookupChild`, and every element of the array
  `OnListChildrenProperties` answers, are handed to the caller with one added
  reference and the wrapper is disposed right after. Answer a wrapper of your
  own, not one the class keeps.
* **The lookup writes on the true path only.** `OnLookupChild` fills its two
  outs when it answers `true` and leaves them alone otherwise, which is the
  contract the C callers rely on: they release both on `true`
  (`ges-timeline-element.c:2022-2023`) and read neither on `false`. An override
  that answers `true` and leaves one empty is reported through the exception
  trap and the slot answers `false` instead.
* **The array is never null.** `ChainUpListChildrenProperties()` answers the
  empty array for an element with no child properties, and an override that
  answers an empty array is the NULL block and the count of zero the C default
  writes.

The six slots that lend a boxed record by pointer — `BaseSrc::do_seek` and
`prepare_seek_segment`, `BaseTransform::filter_meta`, `AudioFilter::setup`,
and the `set_info` of `VideoSink` and `VideoFilter` — are bound: the wrapper
they are handed borrows the value rather than copying it, so what the override
writes lands in the record the caller owns. The borrow lasts for the call and
no longer, which is the boxed-borrow rule above.

### Slots a subclass has to declare

Most slots have an answer for a NULL parent that the element survives, and
`DefineSubclass` accepts a registration without them. Sixteen slots on eleven
classes do not, and the registration says so before it takes the type name:

| Class | Slot | Why |
| --- | --- | --- |
| `Gst.DeviceProvider` | `start` **or** `probe` | `gst_device_provider_start` falls back to `klass->probe` with no NULL check when `start` is NULL, so a provider that declares neither crashes when it is started; either slot closes that call |
| `Aggregator` | `aggregate` | the base class calls it unguarded |
| `AudioBaseSink`, `AudioBaseSrc` | `create_ringbuffer` | without a ring buffer the element cannot leave the NULL state |
| `AudioSink`, `AudioSrc` | `prepare`, `unprepare` | acquiring and releasing the ring buffer start out with a failure that only the slot turns into a success |
| `AudioSink` | `write` | the thread of the ring buffer stops before it starts when the slot is NULL |
| `AudioSrc` | `read` | the same |
| `BaseParse`, `AudioDecoder`, `AudioEncoder`, `VideoDecoder`, `VideoEncoder` | `handle_frame` | the base class calls it for every frame, and for the drain at the end of the stream, unguarded |
| `AudioEncoder` | `set_format` | `gst_audio_encoder_sink_setcaps` opens with `g_return_val_if_fail (klass->set_format != NULL, FALSE)` (`gstaudioencoder.c:1464`), so an encoder without it refuses every caps event with a critical and never negotiates |

A direct `GES.BaseEffect` or `GES.Operation` subclass gets no row of its own: the
library guards its NULL `create_element` (`ges-track-element.c:1024`), so a
subclass that declares nothing is registered and is merely useless — an
`nleoperation` with nothing inside it. The rule is in *An effect for the editing
services* above instead.

### Why `DeviceProvider::start` or `probe` is on that table

`gst_device_provider_start` calls `klass->probe` **without a NULL check** when
`klass->start` is NULL (`gstdeviceprovider.c:476-481`). Only declared slots are
patched into the class (§4.2), so a provider that declares `StopOverride` alone
would leave both slots that matter NULL, and the first `Start()` call on it
would be a call through a NULL function pointer rather than an exception.
`DefineSubclass` refuses that registration instead: declare `StartOverride` or
`ProbeOverride` on every managed provider.

Either one closes the call. With `start` declared, the unguarded branch is never
taken and `probe` is only reached by `GetDevices()` on a provider that is not
started; with `probe` declared and no `start`, that branch calls the managed
slot, which is the C model for a provider that cannot monitor and can only
enumerate what is there right now. `OnProbe` runs under the same start lock as
`OnStart`, so the four members below deadlock inside it just as they do inside
`OnStart`.

Nothing below the slot implements `start` — no class in the chain does — so
`ChainUpStart()` answers `true`, "nothing below the override refuses to
start", and a subclass with no work to do can leave `OnStart` alone.

`stop` has no equivalent hazard: its dispatch is guarded
(`gstdeviceprovider.c:522-536`). Neither has `GetDevices()`, which guards its
own `probe` call: a provider that has not been started answers what `OnProbe`
answers, and an empty list when `probe` is not declared
(`gstdeviceprovider.c:402-433`).

All three slots run with the provider's **start lock held**
(`gstdeviceprovider.c:466-506`, `:530-547`, and `:413-428` for a `probe`
reached from `GetDevices()`), and that `GMutex` is not recursive:
`IsStarted()`, `GetDevices()`, `Start()` and `Stop()` take the same lock
(`:874`, `:413`), so calling any of the four on the same provider from inside
`OnStart`, `OnStop` or `OnProbe` hangs the thread for ever — no exception, no
log.
`DeviceAdd()`, `DeviceRemove()`, `DeviceChanged()` and `HideProvider()` take
the object lock, which is not held across the slot, and `GetBus()` takes no
lock at all: those five are what an override announces with.

### Devices

The device a provider announces can be one of your own. All four properties of
a `GstDevice` — `display-name`, `device-class`, `caps` and `properties` — are
`CONSTRUCT_ONLY` (`gstdevice.c:89-104`), so they are given while the instance
is being built and nothing can write them afterwards: pass them to the
dictionary overload of `NewInstance` (§11, "A managed pad type"), the same way a
`GstPad` takes its `direction`. A provider can answer its own devices from
`OnProbe()` instead of announcing them with `DeviceAdd()`: the caller of the
slot receives a new list and one added reference per device, so every wrapper
the override keeps stays usable and may be answered again, and an already
parented device is refused with a warning on the start path. Neither slot of a
device is required.
`gst_device_create_element` answers NULL and
`gst_device_reconfigure_element` answers `false` when the class leaves the
slot empty (`gstdevice.c:210-215`, `:338-341`), and `ChainUpCreateElement()` /
`ChainUpReconfigureElement()` answer the same.

`OnCreateElement` has a contract the generated documentation states and this is
the reason for it: **answer a new, unparented element on every call and keep no
reference to it — the caller receives a floating reference and may drop it
without ever sinking it.** `gst_device_create_element` hands the answer of the
slot on exactly as it came, and it is the *caller* that owns the floating
reference (`gstdevice.c:206-226`; the doc annotation is `transfer floating`).
`gst-device-monitor` drops an answer it decided against with a bare
`gst_object_unref` and never sinks it (`gst-device-monitor.c:200,205`), while a
caller that adds the element to a bin sinks it there. The binding serves both:
the trampoline references the element once more and forces the floating flag
back on, so the wrapper keeps the reference it owns whichever way the caller
goes — and the base class does not log `The created element should be floating`
for an answer a wrapper had already sunk. What an override must not do is cache
that element: after a caller has bare-unreffed it, the flag is still set on an
object the wrapper owns at one reference, and adding *that* element to a bin
later would hand the bin the wrapper's only reference and free the element
under it.

### The limits

* **`AudioBaseSink` and `AudioBaseSrc` cannot be subclassed directly from
  managed code yet.** Their required `create_ringbuffer` slot has to answer a
  `GstAudioRingBuffer` subclass, and `AudioRingBuffer` is not subclassable;
  derive from `AudioSink` / `AudioSrc`, which bring their own ring buffer.
* **A direct managed `GES.Container` subclass is not supported.**
  `ges_container_group` calls `->group` on every direct child class unguarded
  (`ges-container.c:1026-1033`), and `group` can carry no managed surface, so
  `GES.Container` stays off the allowlist. `Container.UngroupOverride` is
  declared from a clip base instead.
* **The GES transition classes are not subclassable, and a managed effect
  class is not a time effect by itself.** `Transition`, `VideoTransition`,
  `AudioTransition`, `BaseTransitionClip` and `TransitionClip` stay off the
  allowlist because the library only ever builds the native transition types
  (`ges-transition-clip.c:359, 372`). Beside them,
  `ges_effect_class_register_rate_property` is unbound: there is no
  class-level registration, so a managed class is a time effect through the
  chain-up with a rate-carrying description or through the per-instance calls
  in `OnCreateElement` (§11, "A time effect is made in `OnCreateElement`"),
  never through a static declaration.
* **A managed subclass cannot be derived from by another managed subclass.**
  One level only: the chain-up resolves the parent class of the registration,
  and a managed parent's slot would be the same trampoline (§4.4). The surface
  cannot express it — `DefineSubclass` always derives from the wrapped native
  class it is called on.
* **A type defined with the non generic `DefineSubclass` is
  C#-initiated-only.** `new CounterSrc()` works, and so does anything that
  creates the instance natively — an element factory, a `gst_parse_launch`
  description, GES instantiating a type by name — but only for a type that was
  defined with `DefineSubclass<TSelf>`. Without a wrapper factory the instance
  is wrapped as the closest registered ancestor, `TypeRegistry.Fallback` reports
  it once, and its vfuncs chain up for ever: **functional never**. The overload
  is the whole difference, and the fallback is what diagnoses the mistake.
* **No construct properties** on managed types: a property a managed subclass
  installs is refused if it asks for `CONSTRUCT` or `CONSTRUCT_ONLY`, because
  GObject delivers those before any wrapper exists (§5.6). Plain readable and
  writable properties are installed, are settable from a pipeline description,
  and notify like any other; signals are defined with `AddSignal`.
* **`GstAudioSink::stop` is `OnStopDevice`.** Its gir name collides with
  `BaseSink::stop`, which answers a `bool` where the audio one answers nothing,
  so the slot is renamed rather than left out. It stops the device and unblocks
  a pending `OnWrite` as fast as it can, runs on the thread that stops the ring
  buffer under that ring buffer's object lock, and only for a ring buffer that
  had started. Declaring `StopDeviceOverride` **replaces the `reset` fallback**:
  `gst_audio_sink_ring_buffer_stop` calls the `reset` slot only when the `stop`
  slot is NULL (gstaudiosink.c:594-602), so an override that relied on `OnReset`
  running there calls it itself. Chaining up does not bring the fallback back —
  the class slot is the trampoline, and there is no parent slot to reach.
* **A managed pad installs properties and signals through the same facade** as
  everything else: `InstallProperty` and `AddSignal` live on
  `ObjectClassConfig`, which is what the class initialiser of `Gst.Pad` and
  `GstBase.AggregatorPad` is given, so a pad type is not a special case here.
* **An interface can only be declared when the type is defined**, and only
  one the binding provides an implementation of — `GstURIHandler` and
  `GstColorBalance` today. There is no way to add one from the class
  initialiser or afterwards: GObject refuses it (§5.7). Defining a new
  interface from managed code stays out entirely.
* **No `dispose` or `finalize` override**, by design (§1): teardown belongs in
  the `READY` to `NULL` transition of `OnChangeState`, or in `OnStop`.
* **Disposing a managed element that GStreamer still drives** does not crash,
  but the element silently loses its managed behaviour: the wrapper is gone, so
  every vfunc chains up. The ordinary rule of
  [`docs/ownership.md`](ownership.md) applies — do not dispose GObject
  wrappers.

---

*Appendix — gir facts referenced above (verified against
`girs/reference/` at 1.28):*
`Gst-1.0.gir`: 79 `<virtual-method>` elements; `Element` declares 16
(`change_state`, `get_state`, `no_more_pads`, `pad_added`, `pad_removed`,
`post_message`, `provide_clock`, `query`, `release_pad`, `request_new_pad`,
`send_event`, `set_bus`, `set_clock`, `set_context`, `set_state`,
`state_changed`); `ElementClass._gst_reserved` is `fixed-size="18"`.
`GstBase-1.0.gir`: `BaseSrcClass` fields `get_caps … create, alloc, fill`,
`_gst_reserved` `fixed-size="20"`; `BaseTransformClass` leads with
`passthrough_on_same_caps`, `transform_ip_on_passthrough`.
`GObject-2.0.gir`: `TypeInfo` (`class_size` guint16 …), `TypeQuery`,
`type_register_static` (takes `info`), `type_register_static_simple`
(no `class_data`, `introspectable="0"`), `ClassInitFunc`,
`InstanceInitFunc`, `InterfaceInfo`.