using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>Messages with a severity, the page's error text, the callback and how messages are drawn.</summary>
public sealed class QuasarFieldSeverityTests
{
    [Fact]
    public void AStringResultIsAnError()
    {
        QuasarValidationResult result = "Too short.";

        Assert.False(result.IsValid);
        Assert.Equal(["Too short."], result.Errors);
        Assert.Equal(QuasarSeverity.Error, Assert.Single(result.Messages).Severity);
    }

    [Fact]
    public void AWarningKeepsTheResultValid()
    {
        var result = QuasarValidationResult.Warning("Unusually long.");

        Assert.True(result.IsValid);
        Assert.True(result.HasMessages);
        Assert.Empty(result.Errors);
        Assert.Equal(new QuasarValidationMessage("Unusually long.", QuasarSeverity.Warning), Assert.Single(result.Messages));
    }

    [Fact]
    public void InfoAndSuccessKeepTheResultValidToo()
    {
        Assert.True(QuasarValidationResult.Info("Note.").IsValid);
        Assert.True(QuasarValidationResult.Success("Saved.").IsValid);
    }

    [Fact]
    public void MixedMessagesKeepTheirOrderAndOnlyTheErrorBlocks()
    {
        var result = QuasarValidationResult.FromMessages(
            new QuasarValidationMessage("Careful.", QuasarSeverity.Warning),
            new QuasarValidationMessage("Broken."),
            new QuasarValidationMessage("  ", QuasarSeverity.Error));

        Assert.False(result.IsValid);
        Assert.Equal(["Broken."], result.Errors);
        Assert.Equal(["Careful.", "Broken."], result.Messages.Select(m => m.Text), StringComparer.Ordinal);
    }

    [Fact]
    public async Task AWarningFromTheValidatorIsShownAndTheFieldStaysValid()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "a-very-long-name")
            .Add(p => p.Validation, (value, _) => ValueTask.FromResult(QuasarValidationResult.Warning("Unusually long."))));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(cut.Instance.IsValid);
            Assert.Equal("warning", cut.Find(".quasar-input-message").GetAttribute("data-severity"));
            Assert.Equal("Unusually long.", cut.Find(".quasar-message-text").TextContent);
            Assert.Null(cut.Find("input").GetAttribute("aria-invalid"));
            Assert.Empty(cut.Instance.Errors);
            Assert.Single(cut.Instance.Messages);
            Assert.Contains("has-warning", cut.Find(".quasar-input").ClassList, StringComparer.Ordinal);
            Assert.DoesNotContain("is-invalid", cut.Find(".quasar-input").ClassList, StringComparer.Ordinal);
        });
    }

    [Fact]
    public async Task ErrorTextMakesTheFieldInvalidAtOnceWithoutValidation()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Label, "Name")
            .Add(p => p.ErrorText, "That name is taken."));

        Assert.False(cut.Instance.IsValid);
        Assert.Equal("That name is taken.", cut.Find(".quasar-message-text").TextContent);
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.Contains("is-invalid", cut.Find(".quasar-input").ClassList, StringComparer.Ordinal);

        cut.Render(parameters => parameters
            .Add(p => p.Label, "Name")
            .Add(p => p.ErrorText, null));

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.True(cut.Instance.IsValid);
            Assert.Empty(cut.FindAll(".quasar-input-message"));
        });
    }

    [Fact]
    public void ErrorTextWithAWarningSeverityShowsAndNeverBlocks()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.ErrorText, "Looks odd.")
            .Add(p => p.ErrorSeverity, QuasarSeverity.Warning));

        Assert.True(cut.Instance.IsValid);
        Assert.Equal("warning", cut.Find(".quasar-input-message").GetAttribute("data-severity"));
    }

    [Fact]
    public void AnErrorTextOnADisabledFieldIsShownAndDoesNotHoldTheFieldInvalid()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Disabled, true)
            .Add(p => p.ErrorText, "Locked by the server."));

        Assert.Equal("Locked by the server.", cut.Find(".quasar-message-text").TextContent);
        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task TheErrorTextComesBeforeTheValidationMessages()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "x")
            .Add(p => p.ErrorText, "From the page.")
            .Add(p => p.Validation, (_, _) => ValueTask.FromResult<QuasarValidationResult>("From the rule.")));

        await cut.WaitForAssertionAsync(() =>
            Assert.Equal(["From the page.", "From the rule."], cut.Instance.Messages.Select(m => m.Text), StringComparer.Ordinal));
        Assert.Equal(2, cut.FindAll(".quasar-input-errors li").Count);
    }

    [Fact]
    public async Task OnValidatedFiresOnlyWhenTheMessagesChange()
    {
        var seen = new QuasarSyncList<QuasarFieldValidation>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add)));

        // A render with nothing new is silent.
        cut.Render(parameters => parameters
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add)));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(0, seen.Count);

        cut.Render(parameters => parameters
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add))
            .Add(p => p.ErrorText, "Rejected."));
        await cut.WaitForAssertionAsync(() => Assert.Equal(1, seen.Count));
        Assert.False(seen[0].IsValid);
        Assert.Equal(QuasarSeverity.Error, seen[0].Worst);
        Assert.Equal("Rejected.", Assert.Single(seen[0].Messages).Text);

        // The same text again does not raise it twice.
        cut.Render(parameters => parameters
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add))
            .Add(p => p.ErrorText, "Rejected."));
        await QuasarFieldClock.DrainAsync(cut);
        Assert.Equal(1, seen.Count);

        cut.Render(parameters => parameters
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add))
            .Add(p => p.ErrorText, null));
        await cut.WaitForAssertionAsync(() => Assert.Equal(2, seen.Count));
        Assert.True(seen[1].IsValid);
        Assert.Null(seen[1].Worst);
        Assert.Empty(seen[1].Messages);
    }

    [Fact]
    public async Task OnValidatedReportsAValidationResultWithItsWorstSeverity()
    {
        var seen = new List<QuasarFieldValidation>();
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.Value, "abc")
            .Add(p => p.OnValidated, EventCallback.Factory.Create<QuasarFieldValidation>(this, seen.Add))
            .Add(p => p.Validation, (_, _) => ValueTask.FromResult(QuasarValidationResult.FromMessages(
                new QuasarValidationMessage("Note.", QuasarSeverity.Info),
                new QuasarValidationMessage("Careful.", QuasarSeverity.Warning)))));

        await cut.WaitForAssertionAsync(() => Assert.Single(seen));
        Assert.True(seen[0].IsValid);
        Assert.Equal(QuasarSeverity.Warning, seen[0].Worst);
        Assert.Equal(2, seen[0].Messages.Count);
    }

    [Fact]
    public void HidingTheMessagesKeepsThemInThePageForScreenReaders()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.ErrorText, "Fix the dates.")
            .Add(p => p.ShowMessages, false));

        var message = cut.Find(".quasar-input-message");
        Assert.Contains("quasar-sr-only", message.ClassList, StringComparer.Ordinal);
        Assert.Equal("Fix the dates.", cut.Find(".quasar-message-text").TextContent);
        Assert.False(cut.Instance.IsValid);
        Assert.Equal("true", cut.Find("input").GetAttribute("aria-invalid"));
        Assert.Equal(message.Id, cut.Find("input").GetAttribute("aria-describedby"));
        Assert.Empty(cut.FindAll(".quasar-input-reserve"));
    }

    [Fact]
    public void AWarningCarriesAHiddenLabelAndAnErrorDoesNotByDefault()
    {
        using var context = new BunitContext();
        using var warning = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.ErrorText, "Careful.")
            .Add(p => p.ErrorSeverity, QuasarSeverity.Warning));
        using var error = context.Render<QuasarTextField>(parameters => parameters
            .Add(p => p.ErrorText, "Broken."));

        Assert.Equal("Warning:", warning.Find(".quasar-message-label").TextContent);
        Assert.Empty(error.FindAll(".quasar-message-label"));
        Assert.Equal("true", warning.Find(".quasar-message-icon").GetAttribute("aria-hidden"));
    }

    [Fact]
    public void TheFormTranslatesTheLabels()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.MessageLabels, new QuasarMessageLabels { Warning = "Achtung:" })
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.ErrorText), "Vorsicht.");
                builder.AddComponentParameter(2, nameof(QuasarTextField.ErrorSeverity), QuasarSeverity.Warning);
                builder.CloseComponent();
            }));

        Assert.Equal("Achtung:", cut.Find(".quasar-message-label").TextContent);
    }

    [Fact]
    public void TheDefaultLabelsAreEnglishAndAnErrorHasNone()
    {
        var labels = QuasarMessageLabels.Default;

        Assert.Equal("Warning:", labels.For(QuasarSeverity.Warning));
        Assert.Equal("Information:", labels.For(QuasarSeverity.Info));
        Assert.Equal("Success:", labels.For(QuasarSeverity.Success));
        Assert.Equal(string.Empty, labels.For(QuasarSeverity.Error));
        Assert.Equal(string.Empty, labels.For(QuasarSeverity.Normal));
    }

    [Fact]
    public async Task AFieldWithOnlyAWarningIsValidInTheForm()
    {
        await using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.ErrorText), "Heads up.");
                builder.AddComponentParameter(2, nameof(QuasarTextField.ErrorSeverity), QuasarSeverity.Warning);
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        Assert.True(cut.Instance.IsValid);
    }

    [Fact]
    public async Task AnErrorTextOnAFieldMakesTheFormInvalidAndShowsInTheSummary()
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.ShowSummary, true)
            .Add(p => p.ChildContent, builder =>
            {
                builder.OpenComponent<QuasarTextField>(0);
                builder.AddComponentParameter(1, nameof(QuasarTextField.Label), "Name");
                builder.AddComponentParameter(2, nameof(QuasarTextField.ErrorText), "Taken.");
                builder.CloseComponent();
            }));

        await cut.InvokeAsync(() => cut.Instance.ValidateAsync());

        await cut.WaitForAssertionAsync(() =>
        {
            Assert.False(cut.Instance.IsValid);
            Assert.Equal("Name: Taken.", cut.Find(".quasar-form-summary-link").TextContent.Trim());
        });
    }
}
