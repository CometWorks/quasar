using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

public sealed class QuasarFormTests
{
    [Fact]
    public async Task CaptureBaselineReportsTheFormAsCleanAgain()
    {
        var dirtyChanges = new QuasarSyncList<bool>();

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.IsDirtyChanged, EventCallback.Factory.Create<bool>(this, dirtyChanges.Add))
            .Add(p => p.ChildContent, TextField()));

        await cut.Find("input").ChangeAsync("edited");
        await cut.WaitForAssertionAsync(() => Assert.Equal([true], dirtyChanges.Snapshot()));
        Assert.True(cut.Instance.IsDirty);

        // A save loads the new values and takes them as the baseline.
        await cut.InvokeAsync(cut.Instance.CaptureBaseline);

        await cut.WaitForAssertionAsync(() => Assert.Equal([true, false], dirtyChanges.Snapshot()));
        Assert.False(cut.Instance.IsDirty);
    }

    [Fact]
    public async Task ValidityChangesAreReported()
    {
        var validChanges = new QuasarSyncList<bool>();

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.IsValidChanged, EventCallback.Factory.Create<bool>(this, validChanges.Add))
            .Add(p => p.ChildContent, TextField(required: true)));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Contains(false, validChanges.Snapshot());
        });

        await cut.Find("input").ChangeAsync("now valid");

        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsValid));
    }

    [Fact]
    public async Task EmptyRequiredFieldMakesTheFormInvalidWithoutAnyInteraction()
    {
        var validChanges = new QuasarSyncList<bool>();

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.IsValidChanged, EventCallback.Factory.Create<bool>(this, validChanges.Add))
            .Add(p => p.ChildContent, TextField(required: true)));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Contains(false, validChanges.Snapshot());
        });

        // Nothing is shown on the untouched, empty field.
        Assert.Empty(cut.FindAll(".quasar-input-error"));
        Assert.Empty(cut.FindAll(".is-invalid"));
    }

    [Fact]
    public async Task AddingAndRemovingAnInvalidFieldUpdatesTheFormValidity()
    {
        var validChanges = new QuasarSyncList<bool>();
        var showRequired = false;

        RenderFragment Content() => builder =>
        {
            builder.OpenComponent<QuasarTextField>(0);
            builder.AddAttribute(1, "Value", "start");
            builder.CloseComponent();

            if (!showRequired)
                return;

            builder.OpenComponent<QuasarTextField>(2);
            builder.AddAttribute(3, "Required", true);
            builder.CloseComponent();
        };

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.IsValidChanged, EventCallback.Factory.Create<bool>(this, validChanges.Add))
            .Add(p => p.ChildContent, Content()));

        Assert.True(cut.Instance.IsValid);

        // A new, empty required item is added to the form.
        showRequired = true;
        cut.Render(parameters => parameters.Add(p => p.ChildContent, Content()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.False(validChanges.Snapshot().LastOrDefault(true));
        });

        // The item is removed again, and the form must report valid without any other change.
        showRequired = false;
        cut.Render(parameters => parameters.Add(p => p.ChildContent, Content()));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(cut.Instance.IsValid);
            Assert.True(validChanges[validChanges.Count - 1]);
        });
    }

    [Fact]
    public async Task DisabledRequiredFieldDoesNotBlockTheForm()
    {
        var validChanges = new QuasarSyncList<bool>();

        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.IsValidChanged, EventCallback.Factory.Create<bool>(this, validChanges.Add))
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddAttribute(1, "Required", true);
                builder.AddAttribute(2, "Disabled", true);
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        // The required check answers at once; a report queued on the renderer would arrive within the drain.
        await QuasarFieldClock.DrainAsync(cut);

        Assert.True(cut.Instance.IsValid);
        Assert.DoesNotContain(false, validChanges.Snapshot());
    }

    [Fact]
    public async Task FormErrorsRenderAsAnAlertAndClear()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ChildContent, TextField()));

        await cut.InvokeAsync(() => cut.Instance.AddError("Save failed."));

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("Save failed.", cut.Find("[role=alert]").TextContent, StringComparison.Ordinal));

        await cut.InvokeAsync(cut.Instance.ClearErrors);

        await cut.WaitForAssertionAsync(() => Assert.Empty(cut.FindAll("[role=alert]")));
    }

    [Fact]
    public async Task DisposedFieldsLeaveTheForm()
    {
        await using var context = new BunitContext();
        var show = true;
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ChildContent, builder =>
            {
                if (!show)
                    return;
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddAttribute(1, "Required", true);
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() => Assert.False(cut.Instance.IsValid));

        show = false;
        cut.Render(parameters => parameters
            .Add(p => p.ChildContent, builder => { }));

        await cut.WaitForAssertionAsync(() => Assert.True(cut.Instance.IsValid));
    }

    private static RenderFragment TextField(bool required = false) => builder =>
    {
        builder.OpenComponent<QuasarTextField>(0);
        if (required)
            builder.AddAttribute(1, "Required", true);
        else
            builder.AddAttribute(2, "Value", "start");
        builder.CloseComponent();
    };
}
