namespace MusicPlayer.Application;

public sealed record CloseChoice(CloseBehavior Action, bool Remember);

public static class WindowClosing
{
    // The caller supplies the dialog. Keep its synchronization context when resuming.
    public static async Task<CloseBehavior?> DecideAsync(IPlayerPreferences settings,
        Func<CloseChoice?> prompt, CancellationToken ct)
    {
        var behavior = await settings.GetCloseBehaviorAsync(ct);
        ct.ThrowIfCancellationRequested();
        if (behavior is CloseBehavior.Hide or CloseBehavior.Exit) return behavior;
        var choice = prompt();
        if (choice is null) return null;
        if (choice.Remember) await settings.SetCloseBehaviorAsync(choice.Action, ct);
        return choice.Action;
    }
}
