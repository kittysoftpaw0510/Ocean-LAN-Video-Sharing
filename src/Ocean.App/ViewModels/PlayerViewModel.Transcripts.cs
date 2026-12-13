using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Ocean.Core.Media;
using Ocean.Core.Protocol;

namespace Ocean.App.ViewModels;

/// <summary>One line of the transcript panel: when it's said (click: go there) and what.</summary>
public partial class TranscriptLineVm : ObservableObject
{
    public TranscriptLineVm(Cue cue) { Cue = cue; }
    public Cue Cue { get; }
    public string Text => Cue.Text;
    public bool Timed => Cue.Timed;
    public string Time => Cue.Timed ? Core.Format.Duration(TimeSpan.FromSeconds(Cue.Start)) : "";
    [ObservableProperty] private bool _isCurrent;
}

/// <summary>
/// The transcripts of the video playing (subtitles, a song's lyrics: files beside it, see <see cref="Transcripts"/>):
/// the line being said over the picture (C), the whole text in a panel beside it (T). Whether captions show and
/// which language is remembered from one video to the next.
/// </summary>
public partial class PlayerViewModel
{
    [ObservableProperty] private IReadOnlyList<TranscriptDto> _tracks = Array.Empty<TranscriptDto>();
    /// <summary>The transcript loaded (shown over the picture when timed and on, and in the panel).</summary>
    [ObservableProperty] private TranscriptDto? _track;
    [ObservableProperty] private bool _captionsOn = TranscriptPrefs.CaptionsOn;
    /// <summary>What is being said now ("" for nothing).</summary>
    [ObservableProperty] private string _caption = "";
    [ObservableProperty] private bool _transcriptOpen;
    [ObservableProperty] private bool _transcriptLoading;
    [ObservableProperty] private string? _transcriptError;
    [ObservableProperty] private IReadOnlyList<TranscriptLineVm> _lines = Array.Empty<TranscriptLineVm>();

    private IReadOnlyList<Cue> _cues = Array.Empty<Cue>();
    private int _currentLine = -1;
    private string _trackBase = "";
    private int _trackLoad;

    /// <summary>The panel's line being said changed: it scrolls there (unless the user is reading elsewhere).</summary>
    public event Action<TranscriptLineVm>? CurrentLineChanged;

    public bool HasTranscripts => Tracks.Count > 0;
    /// <summary>The loaded transcript has times (a plain text one is only read, in the panel).</summary>
    public bool HasTimedCues => _cues.Count > 0 && _cues[0].Timed;
    public bool ShowCaption => CaptionsOn && Caption.Length > 0;
    public bool CaptionsLit => CaptionsOn && Track is not null && Transcripts.IsTimed(Track.Name);
    public string TranscriptHeader => Track?.Label ?? "Transcript";
    public string TranscriptTip => !HasTranscripts ? ""
        : $"Transcript{(Tracks.Count > 1 ? $" ({Tracks.Count} languages)" : "")}: captions on the video (C), the whole text beside it (T)";

    partial void OnTracksChanged(IReadOnlyList<TranscriptDto> value) { OnPropertyChanged(nameof(HasTranscripts)); OnPropertyChanged(nameof(TranscriptTip)); }
    partial void OnTrackChanged(TranscriptDto? value) { OnPropertyChanged(nameof(CaptionsLit)); OnPropertyChanged(nameof(TranscriptHeader)); }
    partial void OnCaptionsOnChanged(bool value) { OnPropertyChanged(nameof(ShowCaption)); OnPropertyChanged(nameof(CaptionsLit)); }
    partial void OnCaptionChanged(string value) => OnPropertyChanged(nameof(ShowCaption));
    // one panel beside the video at a time
    partial void OnTranscriptOpenChanged(bool value) { if (value) NotesOpen = false; }
    partial void OnNotesOpenChanged(bool value) { if (value) TranscriptOpen = false; }

    /// <summary>A video opened: its transcripts (from <paramref name="urlBase"/> + n), the remembered one loaded.</summary>
    private void SetTracks(IReadOnlyList<TranscriptDto>? tracks, string urlBase)
    {
        _trackLoad++;
        _cues = Array.Empty<Cue>(); _currentLine = -1;
        Lines = Array.Empty<TranscriptLineVm>(); Caption = ""; TranscriptError = null; TranscriptLoading = false;
        _trackBase = urlBase;
        Tracks = tracks ?? (IReadOnlyList<TranscriptDto>)Array.Empty<TranscriptDto>();
        Track = null;
        OnPropertyChanged(nameof(HasTimedCues));
        if (Tracks.Count == 0) { TranscriptOpen = false; return; }
        Track = PickTrack(Tracks);
        _ = LoadTrackAsync(Track);
    }

    /// <summary>The one chosen last time (same label), else this PC's language, else the first with times.</summary>
    private static TranscriptDto PickTrack(IReadOnlyList<TranscriptDto> tracks)
    {
        var timed = tracks.Where(t => Transcripts.IsTimed(t.Name)).ToList();
        var pool = timed.Count > 0 ? timed : tracks.ToList();
        if (TranscriptPrefs.Label is { Length: > 0 } last && pool.FirstOrDefault(t => t.Label == last) is { } same) return same;
        var mine = CultureInfo.CurrentUICulture;
        while (!mine.IsNeutralCulture && mine.Parent != CultureInfo.InvariantCulture) mine = mine.Parent;
        if (pool.FirstOrDefault(t => t.Label.StartsWith(mine.EnglishName, StringComparison.OrdinalIgnoreCase) && !t.Label.Contains("forced")) is { } local) return local;
        return pool.FirstOrDefault(t => !t.Label.Contains("forced")) ?? pool[0];
    }

    private async Task LoadTrackAsync(TranscriptDto track)
    {
        var load = ++_trackLoad;
        _cues = Array.Empty<Cue>(); _currentLine = -1;
        Lines = Array.Empty<TranscriptLineVm>(); Caption = ""; TranscriptError = null;
        OnPropertyChanged(nameof(HasTimedCues));
        TranscriptLoading = true;
        try
        {
            var bytes = await _main.Api.GetBytesAsync(_trackBase + track.N) ?? throw new IOException("not available");
            var (cues, lines) = await Task.Run(() =>
            {
                var c = Transcripts.Parse(Encoding.UTF8.GetString(bytes), track.Name);
                return (c, c.Select(x => new TranscriptLineVm(x)).ToList());
            });
            if (load != _trackLoad) return; // another video, or another language, meanwhile
            _cues = cues;
            Lines = lines;
            if (cues.Count == 0) TranscriptError = "This transcript has no lines Ocean can read.";
            OnPropertyChanged(nameof(HasTimedCues));
            TickTranscript(PositionSeconds);
        }
        catch (Exception ex)
        {
            if (load != _trackLoad) return;
            TranscriptError = "Couldn't get the transcript. " + (Peer is { Online: false } ? "The other PC is offline." : "Try again in a moment.");
            Services.AppLog.Warn("Player", $"transcript {track.Name} of {Title} not loaded", ex);
        }
        finally { if (load == _trackLoad) TranscriptLoading = false; }
    }

    /// <summary>Playback moved: the caption and the panel's current line follow.</summary>
    private void TickTranscript(double seconds)
    {
        if (_cues.Count == 0 || !_cues[0].Timed) { if (Caption.Length > 0) Caption = ""; return; }
        Caption = Transcripts.At(_cues, seconds);
        var i = Transcripts.IndexAt(_cues, seconds);
        if (i == _currentLine || i >= Lines.Count) return;
        if (_currentLine >= 0 && _currentLine < Lines.Count) Lines[_currentLine].IsCurrent = false;
        _currentLine = i;
        if (i >= 0) { Lines[i].IsCurrent = true; CurrentLineChanged?.Invoke(Lines[i]); }
    }

    /// <summary>From the menu: this transcript (captions on when it has times; a plain text one opens the panel).</summary>
    public void ChooseTrack(TranscriptDto track)
    {
        if (!ReferenceEquals(track, Track)) { Track = track; _ = LoadTrackAsync(track); }
        if (Transcripts.IsTimed(track.Name)) { CaptionsOn = true; TranscriptPrefs.Save(true, track.Label); }
        else TranscriptOpen = true;
    }

    public void CaptionsOff() { CaptionsOn = false; TranscriptPrefs.Save(false, Track?.Label); }

    /// <summary>C: captions on or off; what it did, for the OSD.</summary>
    public string ToggleCaptions()
    {
        if (!HasTranscripts) return "No transcript for this video";
        if (CaptionsLit) { CaptionsOff(); return "Captions off"; }
        var t = Track is not null && Transcripts.IsTimed(Track.Name) ? Track : Tracks.FirstOrDefault(x => Transcripts.IsTimed(x.Name));
        if (t is null) { TranscriptOpen = true; return "This transcript has no times: it's beside the video"; }
        ChooseTrack(t);
        return "Captions: " + t.Label;
    }

    /// <summary>T: the whole transcript beside the video, or not.</summary>
    [RelayCommand]
    private void ToggleTranscript()
    {
        if (!HasTranscripts) { Notice = null; Notice = "No transcript for this video"; return; }
        TranscriptOpen = !TranscriptOpen;
    }

    [RelayCommand]
    private void RetryTranscript() { if (Track is { } t) _ = LoadTrackAsync(t); }
}

/// <summary>Captions on or off and the language last chosen, kept from one video (and one run) to the next.</summary>
internal static class TranscriptPrefs
{
    private static readonly string FilePath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Ocean", "transcripts.txt");

    static TranscriptPrefs()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            var lines = File.ReadAllLines(FilePath);
            if (lines.Length > 0) CaptionsOn = lines[0].Trim() != "off";
            if (lines.Length > 1) Label = lines[1].Trim();
        }
        catch { }
    }

    public static bool CaptionsOn { get; private set; } = true;
    public static string? Label { get; private set; }

    public static void Save(bool on, string? label)
    {
        CaptionsOn = on;
        if (label is { Length: > 0 }) Label = label;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
            File.WriteAllLines(FilePath, new[] { on ? "on" : "off", Label ?? "" });
        }
        catch { }
    }
}
