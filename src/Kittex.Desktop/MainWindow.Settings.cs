using Avalonia.Automation;
using Avalonia.Controls;

namespace Kittex.Desktop;

public partial class MainWindow
{
    private void OpenSettings(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => StartAction(ShowSettingsAsync);

    private async Task ProbeKeyAsync()
    {
        try
        {
            _hasOpenAiKey = await InStorageAsync(WindowsCredentialStore.HasOpenAiKey);
        }
        catch (Exception)
        {
            _hasOpenAiKey = false;
            ShowNotice("Kittex couldn’t check the API key in Windows Credential Manager.", "settings", "read_failed");
        }
    }

    private async Task ShowSettingsAsync()
    {
        await ProbeKeyAsync();
        if (_closing)
            return;

        var dialog = new ChatDialog("OpenAI settings");
        dialog.AddText("Requests use your API account and may incur API charges. The API key is stored in Windows Credential Manager.");
        var key = new TextBox
        {
            PasswordChar = '●',
            PlaceholderText = _hasOpenAiKey ? "A key is saved. Enter a key to replace it." : "Enter your OpenAI API key",
            MaxLength = 1200,
        };
        AutomationProperties.SetName(key, "OpenAI API key");
        dialog.AddField("API key", key);
        var model = new TextBox
        {
            Text = _openAiModel,
            PlaceholderText = "Enter a model ID available to your API account",
            MaxLength = 200,
        };
        AutomationProperties.SetName(model, "OpenAI model");
        dialog.AddField("Model", model);
        var message = dialog.AddText("");
        message.IsVisible = false;
        AutomationProperties.SetLiveSetting(message, AutomationLiveSetting.Polite);
        var hasKey = _hasOpenAiKey;
        var pending = false;
        var remove = dialog.AddButton("Remove key");
        remove.IsEnabled = hasKey;
        var cancel = dialog.AddCancel();
        var save = dialog.AddButton("Save settings", primary: true);

        void UpdateButtons()
        {
            remove.IsEnabled = !pending && hasKey;
            cancel.IsEnabled = !pending;
            save.IsEnabled = !pending;
            key.IsEnabled = !pending;
            model.IsEnabled = !pending;
        }

        void Report(string text)
        {
            message.Text = text;
            message.IsVisible = true;
        }

        dialog.Closing += (_, args) => args.Cancel |= pending;
        dialog.Opened += (_, _) =>
        {
            if (hasKey)
                model.Focus();
            else
                key.Focus();
        };

        remove.Click += async (_, _) =>
        {
            pending = true;
            UpdateButtons();
            try
            {
                if (ConnectionPicker.SelectedIndex == 1)
                    await StopStreamAsync();
                await InStorageAsync(WindowsCredentialStore.RemoveOpenAiKey);
                _hasOpenAiKey = hasKey = false;
                key.Text = "";
                key.PlaceholderText = "Enter your OpenAI API key";
                Report("API key removed from Windows Credential Manager.");
                RecordDiagnostic("settings", "key_removed");
                RefreshControls();
            }
            catch (Exception)
            {
                Report("Kittex couldn’t remove the API key from Windows Credential Manager.");
                RecordDiagnostic("settings", "remove_failed");
            }
            finally
            {
                pending = false;
                UpdateButtons();
            }
        };

        save.Click += async (_, _) =>
        {
            var enteredModel = (model.Text ?? "").Trim();
            var enteredKey = (key.Text ?? "").Trim();
            if (enteredModel.Any(character => !char.IsAsciiLetterOrDigit(character) && !".:_-".Contains(character)))
            {
                Report("Enter a valid model ID with no spaces.");
                model.Focus();
                return;
            }

            if (enteredKey.Any(char.IsWhiteSpace))
            {
                Report("Check the API key for spaces or line breaks.");
                key.Focus();
                return;
            }

            pending = true;
            UpdateButtons();
            var saved = false;
            try
            {
                if (enteredModel != _openAiModel)
                {
                    await InStorageAsync(() => SaveOpenAiModel(enteredModel));
                    _openAiModel = enteredModel;
                }

                if (enteredKey.Length > 0)
                {
                    if (ConnectionPicker.SelectedIndex == 1)
                        await StopStreamAsync();
                    await InStorageAsync(() => WindowsCredentialStore.SaveOpenAiKey(enteredKey));
                    _hasOpenAiKey = hasKey = true;
                }

                key.Text = "";
                saved = true;
            }
            catch (ArgumentException)
            {
                Report("Check the API key and try again.");
                RecordDiagnostic("settings", "invalid_key");
            }
            catch (Exception)
            {
                Report("Kittex couldn’t save the OpenAI settings. Check that this profile and Windows Credential Manager are available.");
                RecordDiagnostic("settings", "write_failed");
            }
            finally
            {
                pending = false;
                UpdateButtons();
                RefreshControls();
            }

            if (saved)
            {
                RecordDiagnostic("settings", "saved");
                ClearNotice();
                dialog.Close();
            }
        };

        await dialog.ShowDialog(this);
        key.Text = "";
    }
}
