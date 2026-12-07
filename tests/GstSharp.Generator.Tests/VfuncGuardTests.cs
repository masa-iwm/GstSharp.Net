using GstSharp.Generator.Emit;
using GstSharp.Generator.Semantic;
using Xunit;

namespace GstSharp.Generator.Tests;

/// <summary>
/// The <c>vfuncGuards</c> overlay: C# statements the trampoline of a slot runs
/// around the override - the trampoline counterpart of <c>preconditions</c>.
/// The <c>before</c> statements run first thing inside the try, the
/// <c>after</c> ones once the override answered and the non negative guards
/// passed, before any out is stored, so a statement that throws is reported by
/// the trap and the outs keep what the caller preset; an inout hand over value
/// is already written back by then.
/// </summary>
public sealed class VfuncGuardTests
{
    private const string Body =
        """
            <class name="Widget" c:type="GstWidget" parent="GObject.Object" glib:type-name="GstWidget" glib:get-type="gst_widget_get_type" glib:type-struct="WidgetClass">
              <virtual-method name="handle_frame">
                <return-value transfer-ownership="none">
                  <type name="gboolean" c:type="gboolean"/>
                </return-value>
                <parameters>
                  <instance-parameter name="widget" transfer-ownership="none">
                    <type name="Widget" c:type="GstWidget*"/>
                  </instance-parameter>
                  <parameter name="level" transfer-ownership="none">
                    <type name="gint" c:type="gint"/>
                  </parameter>
                  <parameter name="skipsize" direction="out" caller-allocates="0" transfer-ownership="full">
                    <type name="gint" c:type="gint*"/>
                  </parameter>
                </parameters>
              </virtual-method>
              <virtual-method name="start">
                <return-value transfer-ownership="none">
                  <type name="gboolean" c:type="gboolean"/>
                </return-value>
                <parameters>
                  <instance-parameter name="widget" transfer-ownership="none">
                    <type name="Widget" c:type="GstWidget*"/>
                  </instance-parameter>
                </parameters>
              </virtual-method>
            </class>
            <record name="WidgetClass" c:type="GstWidgetClass" glib:is-gtype-struct-for="Widget">
              <field name="parent_class">
                <type name="GObject.ObjectClass" c:type="GObjectClass"/>
              </field>
              <field name="handle_frame">
                <callback name="handle_frame">
                  <return-value transfer-ownership="none">
                    <type name="gboolean" c:type="gboolean"/>
                  </return-value>
                  <parameters>
                    <parameter name="widget" transfer-ownership="none">
                      <type name="Widget" c:type="GstWidget*"/>
                    </parameter>
                    <parameter name="level" transfer-ownership="none">
                      <type name="gint" c:type="gint"/>
                    </parameter>
                    <parameter name="skipsize" direction="out" caller-allocates="0" transfer-ownership="full">
                      <type name="gint" c:type="gint*"/>
                    </parameter>
                  </parameters>
                </callback>
              </field>
              <field name="start">
                <callback name="start">
                  <return-value transfer-ownership="none">
                    <type name="gboolean" c:type="gboolean"/>
                  </return-value>
                  <parameters>
                    <parameter name="widget" transfer-ownership="none">
                      <type name="Widget" c:type="GstWidget*"/>
                    </parameter>
                  </parameters>
                </callback>
              </field>
            </record>
        """;

    private const string Allowlist = "\"subclassable\": [\"Gst.Widget\"]";

    private const string Before = "managed.ResetWidget();";

    private const string After = "managed.ThrowIfWidget(skipsizeValue);";

    private const string Guard =
        "\"vfuncGuards\": { \"Gst.Widget::handle_frame\": "
        + "{ \"before\": [\"" + Before + "\"], \"after\": [\"" + After + "\"] } }";

    private const string Finally = "RestoreWidget(level);";

    private const string GuardWithFinally =
        "\"vfuncGuards\": { \"Gst.Widget::handle_frame\": "
        + "{ \"before\": [\"" + Before + "\"], \"after\": [\"" + After + "\"], "
        + "\"finally\": [\"" + Finally + "\"] } }";

    /// <summary>
    /// Without the entry the trampoline runs nothing but the override and the
    /// store.
    /// </summary>
    [Fact]
    public void WithoutTheEntryTheTrampolineRunsNoGuard()
    {
        FixtureRun run = Run("{ " + Allowlist + " }");

        string file = run.File("Subclassing/Widget.Subclass.cs");
        Assert.Contains("*skipsize = skipsizeValue;", file, StringComparison.Ordinal);
        Assert.DoesNotContain(Before, file, StringComparison.Ordinal);
        Assert.DoesNotContain(After, file, StringComparison.Ordinal);
    }

    /// <summary>
    /// The before statement stands inside the try, so the trap reports it when
    /// it throws, and ahead of the override.
    /// </summary>
    [Fact]
    public void TheBeforeStatementRunsInsideTheTryAheadOfTheOverride()
    {
        FixtureRun run = Run("{ " + Allowlist + ", " + Guard + " }");

        Assert.DoesNotContain(run.Result.Diagnostics, static d => d.Code == "GEN0067");

        string file = Trampoline(run);
        int invocation = file.IndexOf("managed.On", StringComparison.Ordinal);
        int open = invocation >= 0 ? file.LastIndexOf("try", invocation, StringComparison.Ordinal) : -1;
        int before = file.IndexOf(Before, StringComparison.Ordinal);

        Assert.True(before >= 0, "the before statement was not emitted at all.");
        Assert.True(open >= 0, "the trampoline opens no try around the override.");
        Assert.True(before > open, "the before statement runs outside the try.");
        Assert.True(before < invocation, "the before statement runs after the override.");
    }

    /// <summary>
    /// The after statement stands between the override and the store, so one
    /// that throws leaves the storage as the caller preset it.
    /// </summary>
    [Fact]
    public void TheAfterStatementRunsBetweenTheOverrideAndTheStore()
    {
        FixtureRun run = Run("{ " + Allowlist + ", " + Guard + " }");

        string file = Trampoline(run);
        int invocation = file.IndexOf("managed.On", StringComparison.Ordinal);
        int after = file.IndexOf(After, StringComparison.Ordinal);
        int store = file.IndexOf("*skipsize = skipsizeValue;", StringComparison.Ordinal);

        Assert.True(after >= 0, "the after statement was not emitted at all.");
        Assert.True(after > invocation, "the after statement runs before the override.");
        Assert.True(store >= 0, "the out is not stored at all.");
        Assert.True(after < store, "the after statement runs after the store.");
    }

    /// <summary>
    /// With a non negative out on the same slot, the after statement follows
    /// that guard: a negative answer is refused by the generated guard first.
    /// </summary>
    [Fact]
    public void TheAfterStatementFollowsTheNonNegativeGuard()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", " + Guard + ", \"vfuncNonNegativeOuts\": "
                + "{ \"Gst.Widget::handle_frame#skipsize\": \"widget.c:1 asserts it\" } }");

        string file = Trampoline(run);
        int nonNegative = file.IndexOf("if (skipsizeValue < 0)", StringComparison.Ordinal);
        int after = file.IndexOf(After, StringComparison.Ordinal);

        Assert.True(nonNegative >= 0, "the non negative guard was not emitted at all.");
        Assert.True(nonNegative < after, "the after statement runs ahead of the non negative guard.");
    }

    /// <summary>
    /// A key that names no slot at all is stale, and it is an error: it would
    /// read as a guard and guard nothing.
    /// </summary>
    [Fact]
    public void AKeyThatNamesNoSlotIsReported()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", \"vfuncGuards\": "
                + "{ \"Gst.Widget::nothing\": { \"after\": [\"" + After + "\"] } } }",
            allowErrors: true);

        Diagnostic stale = Assert.Single(run.Result.Diagnostics, static d => d.Code == "GEN0067");
        Assert.Equal(DiagnosticSeverity.Error, stale.Severity);
        Assert.Contains("Gst.Widget::nothing", stale.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// So is a key on a slot that stores no out: its trampoline has no try and
    /// no store, so the statements are not written and the key is reported.
    /// </summary>
    [Fact]
    public void AKeyOnASlotThatStoresNoOutIsReported()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", \"vfuncGuards\": "
                + "{ \"Gst.Widget::start\": { \"before\": [\"" + Before + "\"], \"after\": [\"" + After + "\"] } } }",
            allowErrors: true);

        Diagnostic stale = Assert.Single(run.Result.Diagnostics, static d => d.Code == "GEN0067");
        Assert.Contains("Gst.Widget::start", stale.Message, StringComparison.Ordinal);
        Assert.Contains("whose trampoline stores an out", stale.Message, StringComparison.Ordinal);

        // The slot exists and is bound, so the key is reported for its shape
        // and not because it names nothing.
        string file = run.File("Subclassing/Widget.Subclass.cs");
        Assert.Contains("StartTrampoline(nint", file, StringComparison.Ordinal);
        Assert.DoesNotContain(Before, file, StringComparison.Ordinal);
        Assert.DoesNotContain(After, file, StringComparison.Ordinal);
    }

    /// <summary>
    /// An entry without an after statement is refused while the overlays load:
    /// the after statements are the guard.
    /// </summary>
    [Fact]
    public void AnEntryWithoutAnAfterStatementIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"before\": [\"" + Before + "\"], \"after\": [] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// So is an entry with a blank statement in either list: it would write an
    /// empty line and guard nothing.
    /// </summary>
    [Fact]
    public void AnEntryWithABlankStatementIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"before\": [\"  \"], \"after\": [\"" + After + "\"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("blank statement", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An entry that leaves the after member out altogether is refused like
    /// one that declares it empty.
    /// </summary>
    [Fact]
    public void AnEntryWithoutAnAfterMemberIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"before\": [\"" + Before + "\"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("no after statements", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A blank statement among the after statements is refused as well.
    /// </summary>
    [Fact]
    public void AnEntryWithABlankAfterStatementIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"after\": [\"" + After + "\", \"\"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("blank statement", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A misspelt member is refused rather than silently dropping the
    /// statements it carries; the comment member is allowed.
    /// </summary>
    [Fact]
    public void AnEntryWithAnUnknownMemberIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"$comment\": \"c.c:1\", \"befor\": [\"" + Before
                    + "\"], \"after\": [\"" + After + "\"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'befor'", refused.Message, StringComparison.Ordinal);
        Assert.Contains("'finally'", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// The finally statement is the first statement of the finally block of the
    /// try, ahead of the cleanup the trampoline writes there.
    /// </summary>
    [Fact]
    public void TheFinallyStatementIsTheFirstStatementOfTheFinallyBlock()
    {
        FixtureRun run = Run("{ " + Allowlist + ", " + GuardWithFinally + " }");

        Assert.DoesNotContain(run.Result.Diagnostics, static d => d.Code == "GEN0067");

        string[] lines = Trampoline(run).Split('\n');
        int[] matches = [.. Enumerable.Range(0, lines.Length)
            .Where(index => string.Equals(lines[index].Trim(), Finally, StringComparison.Ordinal))];
        int statement = Assert.Single(matches);

        string[] preceding = [.. lines[..statement]
            .Select(static line => line.Trim())
            .Where(static line => line.Length > 0)
            .TakeLast(2)];
        Assert.Equal(["finally", "{"], preceding);
    }

    /// <summary>
    /// The finally statement stands behind the guards, the override and the
    /// store, and inside the try the trap catches around, so it runs on every
    /// exit, one that throws included.
    /// </summary>
    [Fact]
    public void TheFinallyStatementRunsWhenAGuardOrTheOverrideThrows()
    {
        FixtureRun run = Run("{ " + Allowlist + ", " + GuardWithFinally + " }");

        string file = Trampoline(run);
        int invocation = file.IndexOf("managed.On", StringComparison.Ordinal);
        int open = invocation >= 0 ? file.LastIndexOf("try", invocation, StringComparison.Ordinal) : -1;
        int before = file.IndexOf(Before, StringComparison.Ordinal);
        int after = file.IndexOf(After, StringComparison.Ordinal);
        int store = file.IndexOf("*skipsize = skipsizeValue;", StringComparison.Ordinal);
        int block = file.IndexOf("finally", StringComparison.Ordinal);
        int statement = file.IndexOf(Finally, StringComparison.Ordinal);
        int trap = file.IndexOf("catch (Exception exception)", StringComparison.Ordinal);

        Assert.True(open >= 0, "the trampoline opens no try around the override.");
        Assert.True(open < before, "the before statement runs outside the try.");
        Assert.True(before < invocation, "the before statement runs after the override.");
        Assert.True(invocation < after, "the after statement runs before the override.");
        Assert.True(after < store, "the after statement runs after the store.");
        Assert.True(store < block, "the finally block opens ahead of the store.");
        Assert.True(block < statement, "the finally statement runs outside the finally block.");
        Assert.True(statement < trap, "the finally statement runs outside the trap.");
    }

    /// <summary>
    /// A blank finally statement is refused like a blank before or after one.
    /// </summary>
    [Fact]
    public void AnEntryWithABlankFinallyStatementIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"after\": [\"" + After + "\"], \"finally\": [\" \"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("blank statement", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// An entry without finally statements writes what it wrote before the
    /// member existed, and one with a single finally statement differs from it
    /// by that line alone.
    /// </summary>
    [Fact]
    public void AnEntryWithoutAFinallyMemberEmitsWhatItEmittedBefore()
    {
        string guarded = Run("{ " + Allowlist + ", " + Guard + " }").File("Subclassing/Widget.Subclass.cs");
        string empty = Run(
            "{ " + Allowlist + ", \"vfuncGuards\": { \"Gst.Widget::handle_frame\": "
                + "{ \"before\": [\"" + Before + "\"], \"after\": [\"" + After + "\"], \"finally\": [] } } }")
            .File("Subclassing/Widget.Subclass.cs");
        string withFinally = Run("{ " + Allowlist + ", " + GuardWithFinally + " }")
            .File("Subclassing/Widget.Subclass.cs");

        Assert.Equal(guarded, empty, StringComparer.Ordinal);

        string stripped = string.Join(
            '\n',
            withFinally.Split('\n').Where(static line => !string.Equals(line.Trim(), Finally, StringComparison.Ordinal)));
        Assert.NotEqual(guarded, withFinally, StringComparer.Ordinal);
        Assert.Equal(guarded, stripped, StringComparer.Ordinal);
    }

    /// <summary>
    /// The after statements stay required: an entry with finally statements
    /// alone is refused.
    /// </summary>
    [Fact]
    public void AnEntryWithOnlyAFinallyStatementIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncGuards\": "
                    + "{ \"Gst.Widget::handle_frame\": { \"finally\": [\"" + Finally + "\"] } } }"));

        Assert.Contains("Gst.Widget::handle_frame", refused.Message, StringComparison.Ordinal);
        Assert.Contains("no after statements", refused.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// A finally statement on a slot whose trampoline writes cleanup of its own
    /// into the finally block - here the release of a produced wrapper that is
    /// not a GObject - is set apart from that cleanup by one blank line.
    /// </summary>
    [Fact]
    public void AFinallyStatementIsSetApartFromTheCleanupOfAProducedWrapper()
    {
        const string LookupFinally = "RestoreWidget(prop_name);";
        const string LookupBody =
            """
                <class name="Widget" c:type="GstWidget" parent="GObject.Object" glib:type-name="GstWidget" glib:get-type="gst_widget_get_type" glib:type-struct="WidgetClass">
                  <virtual-method name="lookup_child">
                    <return-value transfer-ownership="none">
                      <type name="gboolean" c:type="gboolean"/>
                    </return-value>
                    <parameters>
                      <instance-parameter name="widget" transfer-ownership="none">
                        <type name="Widget" c:type="GstWidget*"/>
                      </instance-parameter>
                      <parameter name="prop_name" transfer-ownership="none">
                        <type name="utf8" c:type="const gchar*"/>
                      </parameter>
                      <parameter name="pspec" direction="out" caller-allocates="0" transfer-ownership="full" optional="1" allow-none="1">
                        <type name="GObject.ParamSpec" c:type="GParamSpec**"/>
                      </parameter>
                    </parameters>
                  </virtual-method>
                </class>
                <record name="WidgetClass" c:type="GstWidgetClass" glib:is-gtype-struct-for="Widget">
                  <field name="parent_class">
                    <type name="GObject.ObjectClass" c:type="GObjectClass"/>
                  </field>
                  <field name="lookup_child">
                    <callback name="lookup_child">
                      <return-value transfer-ownership="none">
                        <type name="gboolean" c:type="gboolean"/>
                      </return-value>
                      <parameters>
                        <parameter name="widget" transfer-ownership="none">
                          <type name="Widget" c:type="GstWidget*"/>
                        </parameter>
                        <parameter name="prop_name" transfer-ownership="none">
                          <type name="utf8" c:type="const gchar*"/>
                        </parameter>
                        <parameter name="pspec" direction="out" caller-allocates="0" transfer-ownership="full" optional="1" allow-none="1">
                          <type name="GObject.ParamSpec" c:type="GParamSpec**"/>
                        </parameter>
                      </parameters>
                    </callback>
                  </field>
                </record>
            """;

        string directory = Path.Combine(Path.GetTempPath(), "GstSharp.Generator.Tests", Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        FixtureRun run;
        try
        {
            File.WriteAllText(
                Path.Combine(directory, "fixups.json"),
                "{ " + Allowlist + ", \"vfuncGuards\": { \"Gst.Widget::lookup_child\": "
                    + "{ \"after\": [\"" + After + "\"], \"finally\": [\"" + LookupFinally + "\"] } } }");
            run = Fixture.Run(LookupBody, Overlays.Load(directory));
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }

        Assert.DoesNotContain(run.Result.Diagnostics, static d => d.Code == "GEN0067");

        string file = run.File("Subclassing/Widget.Subclass.cs");
        int start = file.IndexOf("LookupChildTrampoline(nint", StringComparison.Ordinal);
        Assert.True(start >= 0, "the trampoline of lookup_child was not emitted.");

        string[] lines = file[start..].Split('\n');
        int block = Array.FindIndex(lines, static line => string.Equals(line.Trim(), "finally", StringComparison.Ordinal));
        int statement = Array.FindIndex(lines, line => string.Equals(line.Trim(), LookupFinally, StringComparison.Ordinal));
        int cleanup = Array.FindIndex(
            lines,
            static line => string.Equals(line.Trim(), "pspecValue?.Dispose();", StringComparison.Ordinal));

        Assert.True(block >= 0, "the trampoline has no finally block.");
        Assert.True(statement >= 0, "the finally statement was not emitted.");
        Assert.True(cleanup >= 0, "the produced wrapper is not released.");
        Assert.Equal(["finally", "{"], [lines[block].Trim(), lines[block + 1].Trim()]);
        Assert.Equal(block + 2, statement);
        Assert.Equal(string.Empty, lines[statement + 1].Trim());
        Assert.Equal(statement + 2, cleanup);
    }

    /// <summary>
    /// The committed trampoline of <c>GstBaseParse::handle_frame</c> restores
    /// the frame buffer first thing inside its finally block, which is what
    /// the <c>vfuncGuards</c> entry of <c>fixups.json</c> asks for.
    /// </summary>
    [Fact]
    public void TheCommittedBaseParseTrampolineRestoresTheFrameBufferInItsFinallyBlock()
    {
        string committed = File.ReadAllText(Path.Combine(
            GirFixture.RepositoryRoot,
            "src",
            "GstSharp.Net.Base",
            "Generated",
            "Subclassing",
            "BaseParse.Subclass.cs")).Replace("\r\n", "\n", StringComparison.Ordinal);

        int start = committed.IndexOf("HandleFrameTrampoline(nint", StringComparison.Ordinal);
        Assert.True(start >= 0, "the committed trampoline of handle_frame was not found.");

        string[] lines = committed[start..].Split('\n');
        int block = Array.FindIndex(lines, static line => string.Equals(line.Trim(), "finally", StringComparison.Ordinal));
        Assert.True(block >= 0, "the committed trampoline of handle_frame has no finally block.");
        Assert.Equal(
            ["finally", "{", "RestoreFrameBuffer(frame);"],
            [lines[block].Trim(), lines[block + 1].Trim(), lines[block + 2].Trim()]);
    }

    private static string Trampoline(FixtureRun run)
    {
        string file = run.File("Subclassing/Widget.Subclass.cs");
        int start = file.IndexOf("HandleFrameTrampoline(nint", StringComparison.Ordinal);
        Assert.True(start >= 0, "the trampoline of handle_frame was not emitted.");
        return file[start..];
    }

    private static FixtureRun Run(string fixups, bool allowErrors = false)
    {
        string directory = Path.Combine(Path.GetTempPath(), "GstSharp.Generator.Tests", Path.GetRandomFileName());
        Directory.CreateDirectory(directory);
        try
        {
            File.WriteAllText(Path.Combine(directory, "fixups.json"), fixups);
            // Only the stale key tests pass allowErrors: they are about an
            // error, so the run has to reach the test rather than fail inside
            // the fixture. Every other run must stay free of errors.
            return Fixture.Run(Body, Overlays.Load(directory), allowErrors: allowErrors);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }
}
