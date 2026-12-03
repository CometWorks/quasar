using Bunit;
using Microsoft.AspNetCore.Components;
using Quasar.Ui.Components;
using Xunit;

namespace Quasar.Tests.Ui;

/// <summary>The A2 form controls keep the page's extras away from names the form or field owns.</summary>
public sealed class QuasarFormHardeningTests
{
    [Fact]
    public void AFormDoesNotTakeSubmissionAttributesFromExtras()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarForm>(parameters => parameters
            .Add(p => p.OnSubmit, EventCallback.Factory.Create(this, () => Task.CompletedTask))
            .AddUnmatched("action", "https://evil.test/")
            .AddUnmatched("method", "post")
            .AddUnmatched("enctype", "text/plain")
            .AddChildContent("content"));

        var form = cut.Find("form");
        Assert.False(form.HasAttribute("action"));
        Assert.False(form.HasAttribute("method"));
        Assert.False(form.HasAttribute("enctype"));
    }

    [Fact]
    public void ASwitchIgnoresACheckedExtra()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSwitch>(parameters => parameters
            .Add(p => p.Label, "Public")
            .Add(p => p.Value, false)
            .AddUnmatched("checked", "checked"));

        Assert.False(cut.Find("input").HasAttribute("checked"));
    }

    [Fact]
    public void ClearableOnANonNullableSelectDrawsNoEmptyChoice()
    {
        using var context = new BunitContext();
        using var cut = context.Render<QuasarSelect<int>>(parameters => parameters
            .Add(p => p.Label, "Count")
            .Add(p => p.Items, [new QuasarOption<int>(1, "One")])
            .Add(p => p.Clearable, true));

        Assert.DoesNotContain(cut.FindAll("option"), option => string.IsNullOrEmpty(option.GetAttribute("value")));
    }
}
