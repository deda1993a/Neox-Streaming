using System.Collections.ObjectModel;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Neox.Chunker.Core;
using Neox.Shared;

namespace Neox.Chunker;

public partial class MainWindow : Window
{
    private static readonly string[] VideoPatterns =
        ["*.mkv", "*.mp4", "*.m4v", "*.mov", "*.ts", "*.m2ts", "*.mts", "*.vob", "*.mpg", "*.mpeg", "*.avi", "*.wmv", "*.webm"];

    private readonly ChunkerSettings _settings = ChunkerSettings.Load();
    private readonly OneDriveAuth _auth;
    private readonly OneDriveClient _drive;
    private CancellationTokenSource? _run;
    private CancellationTokenSource? _signIn;

    public MainWindow()
    {
        InitializeComponent();
        DataContext = this;
        (_auth, _drive) = _settings.Connect();

        OutputBox.Text = string.IsNullOrWhiteSpace(_settings.OutputFolder) ? DefaultOutputFolder() : _settings.OutputFolder;
        SecondsBox.Value = Math.Clamp(_settings.ChunkSeconds, 2, 60);
        CompatibleBox.IsChecked = _settings.AddCompatibleAudio;
        UploadBox.IsChecked = _settings.Upload;
        RemoteBox.Text = _settings.RemoteFolder;
        ClientBox.Text = _settings.ClientId;
        AccountBox.SelectedIndex = Array.IndexOf(AccountTypes, _settings.Tenant) is >= 0 and var known ? known : AccountTypes.Length;
        DirectoryBox.Text = OneDriveOptions.IsOneOrganization(_settings.Tenant) ? _settings.Tenant : "";
        DeleteBox.IsChecked = _settings.DeleteAfterUpload;

        Jobs.CollectionChanged += (_, _) => EmptyText.IsVisible = Jobs.Count == 0;
        DropArea.AddHandler(DragDrop.DragOverEvent, OnDragOver);
        DropArea.AddHandler(DragDrop.DropEvent, OnDrop);
        Closing += (_, _) =>
        {
            _run?.Cancel();
            _signIn?.Cancel();
            ReadSettings();
        };
        _ = ShowSignInStateAsync();
    }

    public ObservableCollection<Job> Jobs { get; } = [];

    /// <summary>The account types of the list, as Microsoft's address names them. The last entry of the list has an ID in their place.</summary>
    private static readonly string[] AccountTypes = ["common", "consumers", "organizations"];

    private void OnAccountChanged(object? sender, SelectionChangedEventArgs e) =>
        DirectoryBox.IsVisible = AccountBox.SelectedIndex == AccountTypes.Length;

    private static string DefaultOutputFolder()
    {
        var videos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrEmpty(videos))
            videos = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(videos, "Neox chunks");
    }

    /// <summary>Takes what is on screen into the settings and saves them.</summary>
    private void ReadSettings()
    {
        _settings.OutputFolder = OutputBox.Text?.Trim() ?? "";
        _settings.ChunkSeconds = (int)(SecondsBox.Value ?? 6);
        _settings.AddCompatibleAudio = CompatibleBox.IsChecked == true;
        _settings.Upload = UploadBox.IsChecked == true;
        _settings.RemoteFolder = string.IsNullOrWhiteSpace(RemoteBox.Text) ? "Neox" : RemoteBox.Text.Trim();
        _settings.ClientId = ClientBox.Text?.Trim() ?? "";
        // An app for one organization signs in at that organization's address. Without its ID the sign-in asks for it.
        _settings.Tenant = AccountBox.SelectedIndex is >= 0 and var known && known < AccountTypes.Length
            ? AccountTypes[known]
            : OneDriveOptions.ReadTenant(DirectoryBox.Text) is { } directory && OneDriveOptions.IsOneOrganization(directory) ? directory : "";
        _settings.DeleteAfterUpload = DeleteBox.IsChecked == true;
        try
        {
            _settings.Save();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            Message.Text = $"The settings could not be saved: {e.Message}";
        }
    }

    public void AddFiles(IEnumerable<string> files)
    {
        foreach (var file in files.Select(Path.GetFullPath))
        {
            if (File.Exists(file) && Jobs.All(j => j.File != file))
                Jobs.Add(new Job(file));
        }
    }

    private async void OnAddClick(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Videos to cut into chunks",
            AllowMultiple = true,
            FileTypeFilter = [new FilePickerFileType("Videos") { Patterns = VideoPatterns }, FilePickerFileTypes.All],
        });
        AddFiles(picked.Select(f => f.TryGetLocalPath()).OfType<string>());
    }

    private void OnRemoveClick(object? sender, RoutedEventArgs e)
    {
        if ((sender as Control)?.DataContext is Job job)
            Jobs.Remove(job);
    }

    private async void OnBrowseClick(object? sender, RoutedEventArgs e)
    {
        var picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = "Folder for the chunks" });
        if (picked.FirstOrDefault()?.TryGetLocalPath() is { } folder)
            OutputBox.Text = folder;
    }

    private void OnDragOver(object? sender, DragEventArgs e) =>
        e.DragEffects = e.DataTransfer.Contains(DataFormat.File) ? DragDropEffects.Copy : DragDropEffects.None;

    private void OnDrop(object? sender, DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles()?.Select(f => f.TryGetLocalPath()).OfType<string>() ?? [];
        // A dropped folder adds the videos inside it.
        AddFiles(files.SelectMany<string, string>(path => Directory.Exists(path)
            ? Directory.EnumerateFiles(path).Where(IsVideo).Order()
            : [path]));
    }

    private static bool IsVideo(string file) =>
        VideoPatterns.Contains("*" + Path.GetExtension(file), StringComparer.OrdinalIgnoreCase);

    private async Task ShowSignInStateAsync()
    {
        var signedIn = await _auth.IsSignedInAsync();
        SignInButton.Content = signedIn ? "Sign out" : "Sign in to OneDrive";
        SignInText.Text = signedIn ? "Signed in to OneDrive" : "Not signed in";
    }

    private async void OnSignInClick(object? sender, RoutedEventArgs e)
    {
        ReadSettings();
        Message.Text = "";
        try
        {
            if (await _auth.IsSignedInAsync())
            {
                await _auth.SignOutAsync();
                return;
            }
            using var cancel = _signIn = new CancellationTokenSource();
            var code = await _auth.StartSignInAsync(cancel.Token);
            CodeText.Text = code.UserCode;
            CodeUrl.Text = code.VerificationUri;
            CodePanel.IsVisible = true;
            await _auth.CompleteSignInAsync(code, cancel.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException)
        {
            Message.Text = error.Message;
        }
        finally
        {
            _signIn = null;
            CodePanel.IsVisible = false;
            await ShowSignInStateAsync();
        }
    }

    private async void OnOpenPageClick(object? sender, RoutedEventArgs e)
    {
        if (Uri.TryCreate(CodeUrl.Text, UriKind.Absolute, out var page) && page.Scheme == Uri.UriSchemeHttps)
            await Launcher.LaunchUriAsync(page);
    }

    private async void OnCopyCodeClick(object? sender, RoutedEventArgs e)
    {
        if (Clipboard is { } clipboard)
            await clipboard.SetTextAsync(CodeText.Text ?? "");
    }

    private void OnCancelSignInClick(object? sender, RoutedEventArgs e) => _signIn?.Cancel();

    private async void OnStartClick(object? sender, RoutedEventArgs e)
    {
        if (_run is not null)
        {
            _run.Cancel();
            return;
        }
        ReadSettings();
        if (await FindProblemAsync() is { } problem)
        {
            Message.Text = problem;
            return;
        }

        var waiting = Jobs.Where(j => !j.Done).ToList();
        var chunker = new VideoChunker(Ffmpeg.Find(_settings.FfmpegFolder)!);
        var uploader = _settings.Upload ? new Uploader(_drive) : null;
        using var cancel = _run = new CancellationTokenSource();
        SetRunning(true);
        var failed = 0;
        try
        {
            foreach (var job in waiting)
            {
                if (!await ProcessAsync(job, chunker, uploader, cancel.Token))
                    failed++;
            }
            Message.Text = failed == 0
                ? uploader is null ? $"Done. The chunks are in {_settings.OutputFolder}" : "Done. Everything is on OneDrive."
                : $"{failed} of {waiting.Count} videos failed. Press Start to try those again.";
        }
        catch (OperationCanceledException)
        {
            Message.Text = "Stopped.";
        }
        finally
        {
            _run = null;
            SetRunning(false);
        }
    }

    private async Task<string?> FindProblemAsync()
    {
        var waiting = Jobs.Where(j => !j.Done).ToList();
        if (waiting.Count == 0)
            return "Add a video first.";
        foreach (var job in waiting)
        {
            if (job.ToTitle(out var problem) is null)
                return $"{job.Name}: {problem}";
        }
        if (_settings.OutputFolder.Length == 0)
            return "Choose a folder for the chunks.";
        if (Ffmpeg.Find(_settings.FfmpegFolder) is null)
            return "ffmpeg and ffprobe were not found. Install ffmpeg, or put both files next to this program.";
        if (_settings.Upload && !await _auth.IsSignedInAsync())
            return "Sign in to OneDrive first, or untick the upload.";
        return null;
    }

    private void SetRunning(bool running)
    {
        StartButton.Content = running ? "Stop" : "Start";
        AddButton.IsEnabled = SignInButton.IsEnabled = !running;
        foreach (var box in (Control[])[OutputBox, SecondsBox, CompatibleBox, UploadBox, RemoteBox, ClientBox, DeleteBox])
            box.IsEnabled = !running;
        if (running)
            Message.Text = "";
    }

    /// <summary>Cuts one video and uploads it. False when it failed; the reason is then shown on its row.</summary>
    private async Task<bool> ProcessAsync(Job job, VideoChunker chunker, Uploader? uploader, CancellationToken ct)
    {
        var title = job.ToTitle(out _)!;
        var options = new ChunkOptions { ChunkSeconds = _settings.ChunkSeconds, AddCompatibleAudio = _settings.AddCompatibleAudio };
        var (output, remote, delete) = (_settings.OutputFolder, _settings.RemoteFolder, _settings.DeleteAfterUpload);
        job.CanEdit = job.CanRemove = false;
        job.Progress = 0;
        job.Status = "Reading the video";
        Stage? stage = null;
        try
        {
            // The work runs away from the window's thread, so that the window stays responsive.
            stage = new Stage(job, "Cutting", 0, uploader is null ? 100 : 50);
            var cutting = stage;
            var result = await Task.Run(() => chunker.ChunkAsync(job.File, output, title, options, cutting, ct), ct);
            stage.Close();

            var summary = $"{result.Manifest.Video.Segments.Count} chunks";
            if (uploader is not null)
            {
                stage = new Stage(job, "Uploading", 50, 100);
                var uploading = stage;
                await Task.Run(() => uploader.UploadAsync(result.Folder, remote, uploading, ct), ct);
                stage.Close();
                summary += ", uploaded to OneDrive";
                if (delete)
                    Directory.Delete(result.Folder, true);
            }
            job.Done = true;
            job.Progress = 100;
            job.Status = string.Join(" ", [$"Done: {summary}.", .. result.Warnings]);
            job.CanRemove = true;
            return true;
        }
        catch (OperationCanceledException)
        {
            stage?.Close();
            job.Status = "Stopped";
            job.CanEdit = job.CanRemove = true;
            throw;
        }
        catch (Exception e) when (e is InvalidOperationException or HttpRequestException or IOException
                                      or UnauthorizedAccessException or OneDriveSignInRequiredException)
        {
            stage?.Close();
            job.Status = $"Failed: {e.Message}";
            job.CanEdit = job.CanRemove = true;
            return false;
        }
    }

    /// <summary>Shows the progress of one step on a row. Reports that arrive after the step ended are dropped.</summary>
    private sealed class Stage(Job job, string label, double from, double to) : IProgress<double>
    {
        private bool _closed;
        private int _last = -1;

        public void Report(double value)
        {
            var percent = (int)(Math.Clamp(value, 0, 1) * 100);
            if (Interlocked.Exchange(ref _last, percent) == percent)
                return;
            Dispatcher.UIThread.Post(() =>
            {
                if (_closed)
                    return;
                job.Progress = from + (to - from) * percent / 100;
                job.Status = $"{label} {percent}%";
            });
        }

        /// <summary>Call on the window's thread.</summary>
        public void Close() => _closed = true;
    }
}
