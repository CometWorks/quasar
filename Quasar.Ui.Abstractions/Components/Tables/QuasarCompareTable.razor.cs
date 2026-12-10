using Microsoft.AspNetCore.Components;

namespace Quasar.Ui.Components;

/// <summary>
/// A <see cref="QuasarDataGrid{T}"/> turned on its side: every record is a column and every field is a row, which is the
/// layout for comparing records. It takes the same <see cref="QuasarTableColumn{T}"/> elements and the same parameters, except
/// those that have no meaning sideways: a row template, <see cref="QuasarTableBase{T}.DetailTemplate"/>, the edit form, a custom
/// footer, resizing, <c language="text">Pin</c> and <c language="text">Priority</c>, and the saved view. Each record is headed by
/// <see cref="QuasarTableBase{T}.RowLabel"/>, or its text form when that is not set. Its records are columns, so
/// <see cref="QuasarTableBase{T}.RowClass"/>, <see cref="QuasarTableBase{T}.RowAttributes"/>,
/// <see cref="QuasarTableBase{T}.OnRowClick"/>, <see cref="QuasarTableBase{T}.PageSizeOptions"/>,
/// <see cref="QuasarTableBase{T}.RowsPerPageChanged"/>, and the inherited move labels and row hint
/// (use <see cref="RecordMoveEarlierLabel"/>, <see cref="RecordMoveLaterLabel"/> and
/// <see cref="RecordMoveHint"/>) have no effect here;
/// setting one writes a warning to the host's log instead of being silently ignored, and the page keeps working.
/// </summary>
/// <typeparam name="T">Record type.</typeparam>
public partial class QuasarCompareTable<T>
{
    /// <summary>Name of the button that moves a record one place earlier. {0} is the record's label.</summary>
    [Parameter] public string RecordMoveEarlierLabel { get; set; } = "Move {0} earlier";

    /// <summary>Name of the button that moves a record one place later. {0} is the record's label.</summary>
    [Parameter] public string RecordMoveLaterLabel { get; set; } = "Move {0} later";

    /// <summary>Tooltip of a record's drag grip.</summary>
    [Parameter] public string RecordMoveHint { get; set; } = "Drag to move this record, or use the buttons";

    /// <inheritdoc />
    protected override Task OnParametersSetAsync()
    {
        WarnMisuse();
        return base.OnParametersSetAsync();
    }

    /// <inheritdoc />
    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        // The columns take their parameters after the compare table does, so a column's Pin or Priority is known only after
        // the first render.
        if (firstRender)
            WarnMisuse();

        return base.OnAfterRenderAsync(firstRender);
    }

    // A wrong parameter is the page author's mistake: it is reported in the log once, never thrown while drawing,
    // because a throw here would end a Blazor Server user's connection.
    private void WarnMisuse()
    {
        var misused = RowClass is not null || RowAttributes is not null || OnRowClick.HasDelegate || OnRowMouseClick.HasDelegate || PageSizeOptions is not null
            || RowsPerPageChanged.HasDelegate || DetailTemplate is not null || EditTemplate is not null || FooterContent is not null
            || Resizable || !string.IsNullOrWhiteSpace(StateKey)
            || MoveRowUpLabel != "Move {0} up" || MoveRowDownLabel != "Move {0} down"
            || MoveHeaderLabel != "Move" || RowMoveHint != "Drag to move this row, or use the buttons"
            || _columns.Exists(column => column.Pin != QuasarColumnPin.None || column.Priority != 1);
        if (misused)
        {
            Warnings.Once("misuse",
                "QuasarCompareTable does not use RowClass, RowAttributes, OnRowClick, OnRowMouseClick, PageSizeOptions, RowsPerPageChanged, DetailTemplate, "
                + "EditTemplate, FooterContent, Resizable, StateKey, MoveRowUpLabel, MoveRowDownLabel, MoveHeaderLabel, RowMoveHint, or a column's Pin or Priority: its records are columns, not rows. "
                + "Use RecordMoveEarlierLabel, RecordMoveLaterLabel and RecordMoveHint. Set the row settings on a QuasarTable or QuasarDataGrid. They are ignored.");
        }
    }


}
