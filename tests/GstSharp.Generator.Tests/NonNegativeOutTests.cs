using GstSharp.Generator.Emit;
using GstSharp.Generator.Semantic;
using Xunit;

namespace GstSharp.Generator.Tests;

/// <summary>
/// The <c>vfuncNonNegativeOuts</c> overlay: an integer out of a slot whose C
/// caller takes no negative value - it loops for ever on one or asserts.
/// Nothing in the gir says so, so the overlay names the parameter, and the
/// trampoline refuses a negative answer before it stores it: the exception
/// trap reports it and the slot answers its failure value.
/// </summary>
public sealed class NonNegativeOutTests
{
    /// <summary>
    /// One subclassable class whose slot is handed a scalar and writes one
    /// out, which is the shape of <c>GstBaseParse::handle_frame</c> with a
    /// gboolean standing in for the flow return: the guard does not depend on
    /// the type of the answer.
    /// </summary>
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
            </record>
        """;

    private const string Allowlist = "\"subclassable\": [\"Gst.Widget\"]";

    private const string Message =
        "\"OnHandleFrame answered a negative skipsize, which handle_frame does not allow.\"";

    /// <summary>
    /// Without the entry the out is stored whatever the override answered.
    /// </summary>
    [Fact]
    public void WithoutTheEntryTheOutIsStoredUnchecked()
    {
        FixtureRun run = Run("{ " + Allowlist + " }");

        string file = run.File("Subclassing/Widget.Subclass.cs");
        Assert.Contains("*skipsize = skipsizeValue;", file, StringComparison.Ordinal);
        Assert.DoesNotContain("answered a negative", file, StringComparison.Ordinal);
    }

    /// <summary>
    /// With it a negative answer throws inside the trampoline before the
    /// store, so the trap reports it and the storage keeps what the caller
    /// preset.
    /// </summary>
    [Fact]
    public void TheEntryRefusesANegativeAnswerBeforeTheStore()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", \"vfuncNonNegativeOuts\": "
                + "{ \"Gst.Widget::handle_frame#skipsize\": \"widget.c:1 asserts it\" } }");

        Assert.DoesNotContain(run.Result.Diagnostics, static d => d.Code == "GEN0066");

        string file = run.File("Subclassing/Widget.Subclass.cs");
        int guard = file.IndexOf("if (skipsizeValue < 0)", StringComparison.Ordinal);
        int message = file.IndexOf(Message, StringComparison.Ordinal);
        int store = file.IndexOf("*skipsize = skipsizeValue;", StringComparison.Ordinal);

        Assert.True(guard >= 0, "the guard was not emitted at all.");
        Assert.True(message > guard, "the frozen message does not follow the guard.");
        Assert.True(store >= 0, "the out is not stored at all.");
        Assert.True(guard < store, "the guard runs after the store.");
        Assert.True(message < store, "the throw runs after the store.");
    }

    /// <summary>
    /// A key that names no parameter of a slot at all is stale, and it is an
    /// error: it would read as a guard and guard nothing.
    /// </summary>
    [Fact]
    public void AKeyThatNamesNoParameterIsReported()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", \"vfuncNonNegativeOuts\": "
                + "{ \"Gst.Widget::handle_frame#nothing\": \"widget.c:1 asserts it\" } }",
            allowErrors: true);

        Diagnostic stale = Assert.Single(run.Result.Diagnostics, static d => d.Code == "GEN0066");
        Assert.Equal(DiagnosticSeverity.Error, stale.Severity);
        Assert.Contains("Gst.Widget::handle_frame#nothing", stale.Message, StringComparison.Ordinal);
    }

    /// <summary>
    /// So is a key whose parameter is of another shape: the scalar the slot is
    /// handed is no out, so the key names a parameter of the slot and still
    /// guards nothing.
    /// </summary>
    [Fact]
    public void AKeyOnAParameterOfAnotherShapeIsReported()
    {
        FixtureRun run = Run(
            "{ " + Allowlist + ", \"vfuncNonNegativeOuts\": "
                + "{ \"Gst.Widget::handle_frame#level\": \"widget.c:1 asserts it\" } }",
            allowErrors: true);

        Diagnostic stale = Assert.Single(run.Result.Diagnostics, static d => d.Code == "GEN0066");
        Assert.Contains("Gst.Widget::handle_frame#level", stale.Message, StringComparison.Ordinal);
        Assert.Contains("names no gint or gint64 out parameter", stale.Message, StringComparison.Ordinal);

        string file = run.File("Subclassing/Widget.Subclass.cs");
        Assert.DoesNotContain("answered a negative", file, StringComparison.Ordinal);
        Assert.DoesNotContain("if (levelValue < 0)", file, StringComparison.Ordinal);
    }

    /// <summary>
    /// An entry that cites nothing is refused while the overlays load: the
    /// citation is what the guard rests on.
    /// </summary>
    [Fact]
    public void AnEntryThatCitesNothingIsRefused()
    {
        InvalidDataException refused = Assert.Throws<InvalidDataException>(
            static () => Run(
                "{ " + Allowlist + ", \"vfuncNonNegativeOuts\": "
                    + "{ \"Gst.Widget::handle_frame#skipsize\": \"  \" } }"));

        Assert.Contains("Gst.Widget::handle_frame#skipsize", refused.Message, StringComparison.Ordinal);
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
