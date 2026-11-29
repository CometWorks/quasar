using System.Reflection;
using System.Text;
using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Time.Testing;
using Quasar.Client.Ui;
using Quasar.Client.Ui.Dialogs;
using Quasar.Client.Ui.Toasts;
using Quasar.Components.Shared;
using Quasar.Ui;
using Quasar.Ui.Components;
using Quasar.Ui.Testing;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Tests for the full-review fixes in the host, the testing package and the public API snapshot (agent FD).</summary>
public sealed class QuasarFullReviewFixHostTests
{
    // ----- code M7 / security L2: AddQuasarUi copies every toast setting -----

    [Fact]
    public void AddQuasarUiRegistersEveryToastSettingTheCallbackSet()
    {
        // Every settable option is given a value that is not its default, so a setting the copy leaves out shows up here,
        // including one added later.
        var settable = typeof(QuasarToastHostOptions).GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Where(property => property is { CanRead: true, CanWrite: true })
            .ToArray();
        Assert.Contains(settable, property => property.Name == nameof(QuasarToastHostOptions.PreventDuplicates));

        var defaults = new QuasarToastHostOptions();
        var services = new ServiceCollection();
        services.AddQuasarUi(options =>
        {
            foreach (var property in settable)
                property.SetValue(options, Changed(property.GetValue(defaults)));
        });

        using var provider = services.BuildServiceProvider();
        var registered = provider.GetRequiredService<QuasarToastHostOptions>();
        foreach (var property in settable)
            Assert.True(Equals(Changed(property.GetValue(defaults)), property.GetValue(registered)), $"{property.Name} was not copied.");
    }

    [Fact]
    public void PreventDuplicatesSetThroughAddQuasarUiMergesARepeatedToast()
    {
        var services = new ServiceCollection();
        services.AddSingleton<TimeProvider>(new FakeTimeProvider());
        services.AddQuasarUi(options => options.PreventDuplicates = true);

        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        var toasts = scope.ServiceProvider.GetRequiredService<IQuasarToastService>();
        var first = toasts.Add("fd-repeat", QuasarSeverity.Error);
        var again = toasts.Add("fd-repeat", QuasarSeverity.Error);

        Assert.Equal(first, again);
        Assert.Single(toasts.Snapshot);
    }

    private static object? Changed(object? value) => value switch
    {
        bool flag => !flag,
        int number => number + 3,
        QuasarToastPosition position => position == QuasarToastPosition.BottomLeft ? QuasarToastPosition.TopCenter : QuasarToastPosition.BottomLeft,
        _ => throw new InvalidOperationException($"Give the test a changed value for {value}."),
    };

    // ----- code M8: the testing package's Close() with no result is a cancel, as in the host -----

    [Fact]
    public async Task ARecordedDialogClosedWithNoResultIsCancelledLikeTheHostsDialog()
    {
        var recording = new QuasarRecordingDialogService();
        var recorded = await recording.ShowAsync<QuasarInlineNotice>("fd recorded");

        // The host's service with a dialog host mounted: the close is recorded and the host finishes it, with the same result rules.
        using var host = new QuasarDialogService();
        host.HostMounted();
        var real = await host.ShowAsync<QuasarInlineNotice>("fd real");
        var entry = Assert.Single(host.Entries);

        recorded.Close();
        real.Close();
        host.FinishClose(entry.Id);

        var recordedResult = await recorded.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None);
        var realResult = await real.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None);
        Assert.True(realResult.Canceled);
        Assert.True(recordedResult.Canceled);
    }

    [Fact]
    public async Task ARecordedDialogClosedWithAnOkResultIsNotCancelled()
    {
        var recording = new QuasarRecordingDialogService();
        var reference = await recording.ShowAsync<QuasarInlineNotice>("fd ok");

        reference.Close(QuasarDialogResult.Ok());

        Assert.False((await reference.Result.WaitAsync(QuasarUiTestDefaults.WaitTimeout, CancellationToken.None)).Canceled);
    }

    // ----- Minor: a long toast message is cut without splitting a surrogate pair -----

    [Theory]
    [InlineData(998)] // the emoji starts at the last kept place: it is left out whole
    [InlineData(997)] // the emoji ends at the last kept place: it is kept whole
    public void ALongToastMessageIsCutBetweenCharactersInTheServiceAndTheTestingPackage(int before)
    {
        var message = new string('x', before) + "\U0001F600" + new string('y', 50);
        using var service = new QuasarToastService(new FakeTimeProvider(), new QuasarToastHostOptions());
        var recording = new QuasarRecordingToastService();

        service.Add(message);
        recording.Add(message);

        foreach (var shown in new[] { Assert.Single(service.Snapshot).Message, Assert.Single(recording.Snapshot).Message })
        {
            Assert.EndsWith("…", shown, StringComparison.Ordinal);
            Assert.True(shown.Length <= QuasarToastService.MaxMessageLength);
            Assert.False(HasReplacementRune(shown));
            Assert.Equal(before == 997, shown.Contains("\U0001F600", StringComparison.Ordinal));
        }
    }

    // True when the text holds a lone surrogate (read as the replacement rune) or the replacement character itself.
    private static bool HasReplacementRune(string text)
    {
        var consumed = 1;
        for (var index = 0; index < text.Length; index += consumed)
        {
            Rune.DecodeFromUtf16(text.AsSpan(index), out var rune, out consumed);
            if (rune == Rune.ReplacementChar)
                return true;
        }

        return false;
    }

    // ----- L45 (QuasarLaterFixesTests:72): the host draws a corner close button only when asked -----

    [Fact]
    public async Task TheHostDrawsACornerCloseButtonOnlyWhenTheOptionsAskForOne()
    {
        await using var context = new QuasarBunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarDialogHost>();
        var dialogs = context.Services.GetRequiredService<IQuasarDialogService>();

        var plain = await dialogs.ShowAsync<FixtureDialog>("fd plain");
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("dialog")));
        Assert.Empty(cut.FindAll("button.quasar-dialog-corner-close"));

        plain.Cancel();
        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("dialog")));

        await dialogs.ShowAsync<FixtureDialog>("fd closable", options: new QuasarDialogOptions { CloseButton = true });
        await cut.WaitForAssertionAsync(() => Assert.Single(cut.FindAll("button.quasar-dialog-corner-close")));
    }

    public sealed class FixtureDialog : ComponentBase
    {
        protected override void BuildRenderTree(RenderTreeBuilder builder) => builder.AddContent(0, "fd dialog");
    }

    // ----- L42: a trace capture keeps only its own test's lines -----

    [Fact]
    public async Task ATraceCaptureDoesNotCollectALineWrittenFromAnotherFlow()
    {
        using var capture = new QuasarTraceCapture();

        // Another test's flow: the flow mark is not carried into work started without the execution context. The
        // suppression is undone before the await, on the thread that made it.
        Task otherFlow;
        using (ExecutionContext.SuppressFlow())
            otherFlow = Task.Run(() => System.Diagnostics.Trace.WriteLine("fd-trace-other-flow"));
        await otherFlow;
        System.Diagnostics.Trace.WriteLine("fd-trace-own-flow");
        await Task.Run(() => System.Diagnostics.Trace.WriteLine("fd-trace-own-task"));

        Assert.Contains(capture.Messages, message => message.Contains("fd-trace-own-flow", StringComparison.Ordinal));
        Assert.Contains(capture.Messages, message => message.Contains("fd-trace-own-task", StringComparison.Ordinal));
        Assert.DoesNotContain(capture.Messages, message => message.Contains("fd-trace-other-flow", StringComparison.Ordinal));
    }

    // ----- code M13: the public API snapshot records the kinds of change that break a plugin -----

    [Fact]
    public void TheSnapshotRecordsAccessorsStaticInterfacesPassingDefaultsAndVisibility()
    {
        var lines = QuasarPublicApiTests.DescribeType(typeof(FixtureApi)).Split('\n', StringSplitOptions.TrimEntries);

        Assert.StartsWith("abstract class ", lines[0], StringComparison.Ordinal);
        Assert.EndsWith(" : Quasar.Tests.Ui.QuasarFullReviewFixHostTests.IFixtureContract", lines[0], StringComparison.Ordinal);
        Assert.Contains("System.Int32 Settable { get; set; }", lines, StringComparer.Ordinal);
        Assert.Contains("System.Int32 InitOnly { get; init; }", lines, StringComparer.Ordinal);
        Assert.Contains("System.Int32 ProtectedSetter { get; protected set; }", lines, StringComparer.Ordinal);
        Assert.Contains("static System.Int32 Shared { get; set; }", lines, StringComparer.Ordinal);
        Assert.Contains("const System.Int32 Answer = 42", lines, StringComparer.Ordinal);
        Assert.Contains("abstract System.Void TakeOut(out System.Int32 value)", lines, StringComparer.Ordinal);
        Assert.Contains("abstract System.Void TakeRef(ref System.Int32 value)", lines, StringComparer.Ordinal);
        Assert.Contains("abstract System.Void TakeIn(in System.Int32 value)", lines, StringComparer.Ordinal);
        Assert.Contains("abstract System.Void TakeDefaults(System.Int32 count = 3, System.String text = \"a\\nb\")", lines, StringComparer.Ordinal);
        Assert.Contains("virtual System.Void Overridable()", lines, StringComparer.Ordinal);
        Assert.Contains("abstract event System.Action Shown", lines, StringComparer.Ordinal);
        Assert.Contains("protected abstract event System.Action Guarded", lines, StringComparer.Ordinal);
        Assert.Contains("protected new()", lines, StringComparer.Ordinal);
        Assert.DoesNotContain(lines, line => line.Contains("Hidden", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSnapshotRecordsEnumValuesAndOperators()
    {
        var level = QuasarPublicApiTests.DescribeType(typeof(FixtureLevel)).Split('\n', StringSplitOptions.TrimEntries);
        Assert.EndsWith("FixtureLevel : Byte", level[0], StringComparison.Ordinal);
        Assert.Contains("Low = 1", level, StringComparer.Ordinal);
        Assert.Contains("High = 5", level, StringComparer.Ordinal);

        var value = QuasarPublicApiTests.DescribeType(typeof(FixtureValue)).Split('\n', StringSplitOptions.TrimEntries);
        Assert.StartsWith("readonly struct ", value[0], StringComparison.Ordinal);
        Assert.Contains("static Quasar.Tests.Ui.QuasarFullReviewFixHostTests.FixtureValue op_Implicit(System.Int32 value)", value, StringComparer.Ordinal);

        // The kit's own implicit operator, which lets a validator return a plain string.
        var result = QuasarPublicApiTests.DescribeType(typeof(QuasarValidationResult)).Split('\n', StringSplitOptions.TrimEntries);
        Assert.Contains(result, line => line.StartsWith("static Quasar.Ui.Components.QuasarValidationResult op_Implicit(System.String ", StringComparison.Ordinal));
    }

    [Fact]
    public void TheSnapshotDifferenceNamesADuplicatedLineAndAMovedLine()
    {
        var duplicated = QuasarPublicApiTests.Difference("class A\n  Int32 X { get; }\n", "class A\n  Int32 X { get; }\n  Int32 X { get; }\n");
        Assert.Contains("class A :: Int32 X { get; }", duplicated[duplicated.IndexOf("Added:", StringComparison.Ordinal)..], StringComparison.Ordinal);

        var moved = QuasarPublicApiTests.Difference("enum E\n  A = 0\n  B = 1\n", "enum E\n  B = 1\n  A = 0\n");
        Assert.Contains("First difference at line 2", moved, StringComparison.Ordinal);
    }

    public interface IFixtureContract
    {
        int Settable { get; }
    }

    public abstract class FixtureApi : IFixtureContract
    {
        public const int Answer = 42;

        public static int Shared { get; set; }

        public int Settable { get; set; }

        public int InitOnly { get; init; }

        public int ProtectedSetter { get; protected set; }

        public abstract event Action? Shown;

        protected abstract event Action? Guarded;

        internal abstract event Action? Hidden;

        public abstract void TakeOut(out int value);

        public abstract void TakeRef(ref int value);

        public abstract void TakeIn(in int value);

        public abstract void TakeDefaults(int count = 3, string text = "a\nb");

        public virtual void Overridable()
        {
            ProtectedSetter++;
        }
    }

    public enum FixtureLevel : byte
    {
        Low = 1,
        High = 5,
    }

    public readonly struct FixtureValue(int value)
    {
        public int Value { get; } = value;

        public static implicit operator FixtureValue(int value) => new(value);
    }
}
