using Argonaut.Engine.Settings;
using Argonaut.Shell;
using Argonaut.Shell.Tabs;
using Argonaut.Tests.Support;

namespace Argonaut.Tests.Shell;

/// <summary>What the window keeps for itself: the appearance choices, remembered between runs.</summary>
public sealed class MainWindowViewModelTests
{
    private static MainWindowViewModel CreateViewModel(ISettingsStore settings)
    {
        var shared = new SharedTabState(settings);
        return new(settings, shared.Tabs, shared.SavedSources, () => TestTabs.Create(settings, TestSchemas.Catalog(), shared: shared));
    }

    [Fact]
    public void ToggleTheme_CyclesSystemLightDark()
    {
        var vm = CreateViewModel(SettingsStore.InMemory());

        Assert.Equal(ThemeMode.System, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.Light, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.Dark, vm.ThemeMode);
        vm.ToggleTheme();
        Assert.Equal(ThemeMode.System, vm.ThemeMode);
    }

    [Fact]
    public void ToggleContentFont_TogglesAndPersists()
    {
        var settings = SettingsStore.InMemory();
        var vm = CreateViewModel(settings);

        Assert.Equal(ContentFontMode.Monospace, vm.ContentFontMode);
        vm.ToggleContentFont();
        Assert.Equal(ContentFontMode.SansSerif, vm.ContentFontMode);
        vm.ToggleContentFont();
        Assert.Equal(ContentFontMode.Monospace, vm.ContentFontMode);

        vm.ToggleContentFont();
        Assert.Equal(ContentFontMode.SansSerif, CreateViewModel(settings).ContentFontMode);
    }
}
