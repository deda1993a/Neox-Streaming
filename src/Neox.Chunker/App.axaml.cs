using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;

namespace Neox.Chunker;

public partial class App : Application
{
    public override void Initialize() => AvaloniaXamlLoader.Load(this);

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow();
            // Videos dropped on the program's icon, or chosen with "Open with", arrive as arguments.
            window.AddFiles(desktop.Args ?? []);
            desktop.MainWindow = window;
        }
        base.OnFrameworkInitializationCompleted();
    }
}
