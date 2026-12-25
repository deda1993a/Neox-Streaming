using System.ComponentModel;
using System.Runtime.CompilerServices;
using Neox.Chunker.Core;

namespace Neox.Chunker;

/// <summary>One video in the list, with what it will be called on the platform.</summary>
public sealed class Job : INotifyPropertyChanged
{
    private string _status = "Waiting";
    private double _progress;
    private bool _canEdit = true;
    private bool _canRemove = true;

    public Job(string file)
    {
        File = file;
        var info = FileNameParser.Parse(file);
        Title = info.Title;
        Series = info.Series ?? "";
        Season = info.Season?.ToString() ?? "";
        Episode = info.Episode?.ToString() ?? "";
        Year = info.Year?.ToString() ?? "";
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string File { get; }
    public string Name => Path.GetFileName(File);
    public string Title { get; set; }
    public string Series { get; set; }
    public string Season { get; set; }
    public string Episode { get; set; }
    public string Year { get; set; }
    public bool Done { get; set; }

    public string Status
    {
        get => _status;
        set => Set(ref _status, value);
    }

    /// <summary>From 0 to 100.</summary>
    public double Progress
    {
        get => _progress;
        set => Set(ref _progress, value);
    }

    public bool CanEdit
    {
        get => _canEdit;
        set => Set(ref _canEdit, value);
    }

    /// <summary>False while the video is being cut or uploaded.</summary>
    public bool CanRemove
    {
        get => _canRemove;
        set => Set(ref _canRemove, value);
    }

    /// <summary>Null with a message when a number field holds something else.</summary>
    public TitleInfo? ToTitle(out string? problem)
    {
        problem = null;
        int? season = null, episode = null, year = null;
        foreach (var (text, name, set) in new (string, string, Action<int>)[]
                 { (Season, "season", v => season = v), (Episode, "episode", v => episode = v), (Year, "year", v => year = v) })
        {
            if (string.IsNullOrWhiteSpace(text))
                continue;
            if (!int.TryParse(text.Trim(), out var number) || number < 0)
            {
                problem = $"The {name} must be a number.";
                return null;
            }
            set(number);
        }
        if (string.IsNullOrWhiteSpace(Title))
        {
            problem = "The title is empty.";
            return null;
        }
        var series = string.IsNullOrWhiteSpace(Series) ? null : Series.Trim();
        return new TitleInfo
        {
            Title = Title.Trim(),
            Series = series,
            Season = series is null ? null : season,
            Episode = series is null ? null : episode,
            Year = year,
        };
    }

    private void Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return;
        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
