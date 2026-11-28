namespace Quasar.Ui.Components;

/// <summary>
/// App-wide defaults for <see cref="QuasarGrid"/>. The host registers them once, for example through
/// <c language="text">AddQuasarUi(configureToasts: null, configureGrid: grid =&gt; grid.FollowWindow = true)</c>.
/// An app that registers nothing gets the defaults below. Each grid can still set its own value.
/// </summary>
public sealed class QuasarGridOptions
{
    /// <summary>
    /// When true, every grid whose own <see cref="QuasarGrid.FollowWindow"/> is not set follows the browser window's width
    /// instead of its own box. Defaults to false: grids follow their own box.
    /// </summary>
    public bool FollowWindow { get; set; }
}
