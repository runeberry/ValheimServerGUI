using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.DependencyInjection;
using ValheimServerGUI.App.Services;
using ValheimServerGUI.App.Tests.Fakes;
using ValheimServerGUI.App.ViewModels;
using ValheimServerGUI.App.Views;
using ValheimServerGUI.Game;
using ValheimServerGUI.Tools;
using ValheimServerGUI.Tools.Logging;
using Xunit;

namespace ValheimServerGUI.App.Tests.Views;

// The strip at the top of the window behaves as an application menu bar: the menu spans only its items, so a click on
// the bar's empty space dismisses an open menu, and the strip draws the bar's single bottom edge across its full width.
public class MainWindowMenuBarTests
{
    private static readonly System.IServiceProvider Core =
        new ServiceCollection().AddValheimCore().BuildServiceProvider();

    private static MainWindow ShowWindow()
    {
        var shell = new ShellLauncher(new Services.RecordingSystemShell(), TestLog.Silent);
        var vm = new MainWindowViewModel(
            Core.GetRequiredService<IServerManager>(), new FakeUserPreferencesProvider(),
            new FakeServerPreferencesProvider(), Core.GetRequiredService<IWorldPreferencesProvider>(),
            Core.GetRequiredService<ISteamCloudWorldProvider>(), Core.GetRequiredService<IIpAddressProvider>(),
            Core.GetRequiredService<IPlayerDataRepository>(), Core.GetRequiredService<IApplicationLogger>(),
            new FakeSoftwareUpdateProvider(), shell,
            Core.GetRequiredService<IValheimPathResolver>(), Core.GetRequiredService<IPlayerListImportService>());
        vm.LoadProfile(new ServerPreferences { ProfileName = "Menu" });
        // Wide enough that the bar has empty space between the menu and the profile controls in the test culture, whose
        // key-echo headers are much longer than English.
        var window = new MainWindow(vm) { Width = 1200 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static Point CenterOf(Control control, Visual relativeTo)
        => control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), relativeTo)!.Value;

    [AvaloniaFact]
    public void Clicking_the_bar_s_empty_space_closes_an_open_menu()
    {
        var window = ShowWindow();
        var menu = window.GetVisualDescendants().OfType<Menu>().Single();
        var items = menu.Items.OfType<MenuItem>().ToList();
        var file = items.First();
        var profile = window.FindControl<Control>("ProfileDropdown")!;

        window.MouseDown(CenterOf(file, window), MouseButton.Left);
        window.MouseUp(CenterOf(file, window), MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
        Assert.True(file.IsSubMenuOpen);

        // Halfway between the last menu item and the profile controls, on the bar's center line.
        var lastRight = items.Last().TranslatePoint(new Point(items.Last().Bounds.Width, 0), window)!.Value.X;
        var profileLeft = profile.TranslatePoint(default, window)!.Value.X;
        var empty = new Point((lastRight + profileLeft) / 2, CenterOf(file, window).Y);
        window.MouseDown(empty, MouseButton.Left);
        window.MouseUp(empty, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();

        Assert.False(file.IsSubMenuOpen);
        Assert.False(menu.IsOpen);
        window.Close();
    }

    [AvaloniaFact]
    public void The_bar_draws_one_bottom_edge_across_its_full_width()
    {
        var window = ShowWindow();
        var menu = window.GetVisualDescendants().OfType<Menu>().Single();
        var strip = menu.GetVisualAncestors().OfType<Border>().First(b => b.BorderThickness.Bottom > 0);

        Assert.Equal(window.ClientSize.Width, strip.Bounds.Width);
        // The menu inside the strip draws no edge of its own, or its edge doubles the strip's under the menu's items.
        Assert.Equal(default, menu.BorderThickness);
        window.Close();
    }
}
