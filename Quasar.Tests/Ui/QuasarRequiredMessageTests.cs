using Bunit;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The text of a required field: its own, the form's, or the default, with the label filled in.</summary>
public sealed class QuasarRequiredMessageTests
{
    private const string Default = "This field is required.";

    [Theory]
    [InlineData("Plain text", "Name", "Plain text")]
    [InlineData("{0} is required.", "Name", "Name is required.")]
    [InlineData("Enter {0}, please. {0}!", "Port", "Enter Port, please. Port!")]
    [InlineData("{0} is required.", "", "is required.")]
    [InlineData("{0} is required.", null, "is required.")]
    [InlineData("{0}", "Name", "Name")]
    public void TheLabelReplacesEveryMarker(string template, string? label, string expected)
    {
        Assert.Equal(expected, QuasarRequiredText.ApplyLabel(template, label));
    }

    [Fact]
    public void ATemplateWithoutAMarkerIsReturnedAsIs()
    {
        const string template = "Fill this in.";

        Assert.Same(template, QuasarRequiredText.ApplyLabel(template, "Name"));
    }

    [Fact]
    public async Task AFieldShowsItsOwnRequiredMessageWithTheLabel()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Server name")
            .Add(p => p.Required, true)
            .Add(p => p.RequiredMessage, "{0} required."));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Server name required.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task TheFormSuppliesTheTextToEveryFieldInIt()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.RequiredMessage, "{0}: please fill this in.")
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
                builder.AddComponentParameter(2, nameof(QuasarTextField.Required), true);
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Name: please fill this in.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task AFieldsOwnTextBeatsTheFormsText()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.RequiredMessage, "From the form.")
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Required), true);
                builder.AddComponentParameter(2, nameof(QuasarTextField.RequiredMessage), "From the field.");
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("From the field.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task WithNoTextAnywhereTheEnglishDefaultStays()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Required, true));

        await cut.Find("input").TriggerEventAsync("onblur", new FocusEventArgs());

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains(Default, cut.Find(".quasar-input-error").TextContent, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ChangingTheLabelChangesTheNextMessage()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "First")
            .Add(p => p.Required, true)
            .Add(p => p.RequiredMessage, "{0} is required."));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());
        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("First is required.", cut.Find(".quasar-message-text").TextContent));

        cut.Render(parameters => parameters
            .Add(p => p.Label, "Second")
            .Add(p => p.Required, true)
            .Add(p => p.RequiredMessage, "{0} is required."));
        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal("Second is required.", cut.Find(".quasar-message-text").TextContent));
    }

    [Fact]
    public async Task ACheckboxUsesTheFormsTextToo()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.RequiredMessage, "Needed: {0}")
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarCheckbox>(0);
                builder.AddComponentParameter(1, nameof(QuasarCheckbox.Label), "Accept terms");
                builder.AddComponentParameter(2, nameof(QuasarCheckbox.Required), true);
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
            Assert.Contains("Needed: Accept terms", cut.Markup, StringComparison.Ordinal));
    }
}
