using System.Text;
using Argonaut.Engine.Logging;
using Argonaut.Engine.Settings;
using Argonaut.Features.Json;
using Argonaut.Shell;
using Argonaut.Tests.Support;
using Avalonia;
using Avalonia.Controls;
using static Argonaut.Tests.Support.HeadlessUi;

namespace Argonaut.Tests.Shell;

/// <summary>The real window over its real view models: what it draws follows the tab on show.</summary>
public sealed class MainWindowTests : IDisposable
{
    private readonly string path = Path.Combine(Path.GetTempPath(), $"window-{Guid.NewGuid():N}.json");

    public void Dispose() => File.Delete(path);

    [Fact]
    public async Task OpeningAFile_ShowsItInTheTitleTheContentAndTheStatusBar()
    {
        File.WriteAllBytes(path, Encoding.UTF8.GetBytes("""{"a": [1, 2]}"""));
        var window = new MainWindow(SettingsStore.InMemory(), TestSchemas.Catalog(), NullDiagnosticLog.Instance,
            launcher: new RecordingSystemLauncher());
        try
        {
            window.Show();
            await PumpAsync();
            Assert.True(window.FindControl<Control>("EmptyState")!.IsVisible);
            Assert.Equal("Argonaut", window.Title);

            await window.OpenInitialFileAsync(path);
            await PumpAsync();

            Assert.False(window.FindControl<Control>("EmptyState")!.IsVisible);
            Assert.Equal($"Argonaut — {Path.GetFileName(path)}", window.Title);
            Assert.StartsWith(Path.GetDirectoryName(path)!, window.FindControl<TextBlock>("StatusText")!.Text);
            Assert.IsType<JsonViewModel>(window.FindControl<ContentControl>("ContentArea")!.Content);
            Assert.True(window.FindControl<Control>("CompareFileButton")!.IsVisible);
            Assert.Equal("JSON", (window.FindControl<ComboBox>("ViewSwitcherComboBox")!.SelectedItem as DocumentViewOption)?.DisplayName);
        }
        finally
        {
            window.Close();

            // The window chooses the content font for the whole app; the next test starts without one.
            Application.Current!.Resources.Remove("AppContentFontFamily");
        }
    }
}
