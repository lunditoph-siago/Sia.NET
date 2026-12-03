namespace Sia;

public sealed class TickMessage(SystemStage stage) : IWorldMessage
{
    private readonly TaskCompletionSource _completion =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public SystemStage Stage { get; } = stage;
    public Task Completion => _completion.Task;

    void IWorldMessage.Reject(Exception error) => _completion.TrySetException(error);

    public void Execute(in WorldContext context)
    {
        try {
            if (!ReferenceEquals(Stage.World, context.World)) {
                throw new ArgumentException("The stage was created for a different world.", nameof(context));
            }
            Stage.Tick(context.Cancellation);
            _completion.TrySetResult();
        }
        catch (Exception error) {
            _completion.TrySetException(error);
            throw;
        }
    }
}
