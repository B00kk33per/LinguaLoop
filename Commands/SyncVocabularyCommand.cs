using LinguaLoop.Services;

namespace LinguaLoop.Commands;

public sealed class SyncVocabularyCommand(IWindowCommandContext context, AppLogger logger, Action<string, Exception> onError)
    : LoggedCommand("Sync vocabulary", logger, onError)
{
    private readonly AppLogger _logger = logger;

    protected override async Task ExecuteAsync(object? parameter)
    {
        try
        {
            var settings = context.Settings;
            var remote = GitVocabularySync.NormalizeRepository(context.VocabularyRepositoryBox.Text);
            if (!Guid.TryParseExact(settings.SyncDeviceId, "N", out _))
                settings.SyncDeviceId = Guid.NewGuid().ToString("N");
            settings.VocabularyRepositoryUrl = remote;
            await context.SettingsStore.SaveAsync(settings);

            context.SetBusy(true, "Syncing vocabulary with Git…");
            context.VocabularySyncStatus.Text = "Merging vocabulary…";
            var result = await new GitVocabularySync().SynchronizeAsync(
                context.Repository, remote, settings.SyncDeviceId);
            context.VocabularyRepositoryBox.Text = remote;
            await context.Repository.ApplyVocabularySyncAsync(result.Items);
            await context.RefreshVocabularyAsync();
            await context.RefreshStatisticsAsync();
            context.ResetVocabularyEditor();
            if (context.CurrentCard is { } active)
            {
                var updated = await context.Repository.GetCardByIdAsync(active.Id);
                if (updated is null || updated.Prompt != active.Prompt ||
                    updated.Translation != active.Translation || updated.PromptLanguage != active.PromptLanguage)
                {
                    context.CurrentCard = null;
                    context.CurrentExercise = null;
                    context.CheckButton.IsEnabled = false;
                    context.DisplayPromptText("Vocabulary updated. Choose Next for a new exercise.");
                    context.AnswerBox.Text = string.Empty;
                    context.FeedbackBox.Text = string.Empty;
                    context.HintPanel.IsVisible = false;
                    context.PracticeStatus.Text = "Vocabulary updated. Choose Next to continue.";
                }
            }
            context.VocabularySyncStatus.Text = $"Synced {result.Items.Count(item => !item.IsDeleted)} vocabulary items at {DateTime.Now:t}. Branch: {GitVocabularySync.BranchName}. Use the same repository on your other devices.";
        }
        catch (Exception exception)
        {
            _logger.Error("Vocabulary sync failed", exception);
            context.VocabularySyncStatus.Text = $"Sync failed: {exception.Message} You can retry.";
        }
        finally
        {
            context.SetBusy(false);
        }
    }
}
