namespace Quasar.Services;

/// <summary>Reports a workflow checkpoint or a detail within the current checkpoint, in execution order.</summary>
internal sealed class OperationStageProgress(Action<int?, int?, string> publish) : IProgress<string>
{
    private readonly Action<int?, int?, string> _publish = publish;

    public void Report(string message) => _publish(null, null, message);

    public static void Report(IProgress<string>? progress, int stage, int total, string message)
    {
        if (progress is OperationStageProgress numbered) numbered._publish(stage, total, message);
        else progress?.Report(message);
    }

    // Release selection and dependency freezing precede either the plain or the content preparation.
    public static IProgress<string>? After(IProgress<string>? progress, int completed) =>
        progress is OperationStageProgress numbered
            ? new OperationStageProgress((stage, total, message) => numbered._publish(stage + completed, total + completed, message))
            : progress;
}
