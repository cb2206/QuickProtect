using System.ComponentModel;
using System.Runtime.CompilerServices;
using QuickProtect.Core.Models;

namespace QuickProtect.Core.Services;

/// <summary>
/// Application settings and per-camera/per-profile layout state. Cross-platform
/// port of the macOS <c>AppSettings</c>: connection details, stream-quality
/// preferences, layout profiles (camera order/size/visibility), pinned floating
/// windows, appearance, and the global hotkey. Sensitive values go through
/// <see cref="ISecretStore"/>; everything else through <see cref="IPreferences"/>.
/// </summary>
public sealed partial class AppSettings : INotifyPropertyChanged
{
    private readonly IPreferences _prefs;
    private readonly ISecretStore _secrets;
    public ILaunchAtLogin LaunchManager { get; set; } = new NoopLaunchAtLogin();

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Raise([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    public static AppSettings Shared { get; private set; } = null!;
    public static AppSettings Configure(IPreferences prefs, ISecretStore secrets)
        => Shared = new AppSettings(prefs, secrets);

    public AppSettings(IPreferences prefs, ISecretStore secrets)
    {
        _prefs = prefs;
        _secrets = secrets;
        _streamKeepAliveSeconds = ClampStreamKeepAlive(_prefs.GetInt(Keys.StreamKeepAliveSeconds) ?? StreamKeepAliveDefault);
        _pauseDecodeWhileClosed = _prefs.GetBool(Keys.PauseDecodeWhileClosed) ?? true;
        _keepPanelOpen = _prefs.GetBool(Keys.KeepPanelOpen) ?? false;
        _panelAlwaysOnTop = _prefs.GetBool(Keys.PanelAlwaysOnTop) ?? true;
        _shapePanelToGrid = _prefs.GetBool(Keys.ShapePanelToGrid) ?? true;
        _highlightActivity = _prefs.GetBool(Keys.HighlightActivity) ?? true;
        _wallMonitorDisplay = _prefs.GetString(Keys.WallMonitorDisplay);
        _browserTarget = BrowserTargetExtensions.FromRawValue(_prefs.GetString(Keys.BrowserTarget));
        _defaultStreamQuality = StreamQualityExtensions.FromRawValue(_prefs.GetString(Keys.DefaultStreamQuality)) ?? StreamQuality.Auto;
        _appearance = (AppearanceMode)(_prefs.GetInt(Keys.Appearance) ?? 0);
        _accentColorHex = _prefs.GetString(Keys.AccentColorHex) ?? "0a84ff";
        _hasCompletedOnboarding = _prefs.GetBool(Keys.HasCompletedOnboarding) ?? false;
        _showFocusOverlayControls = _prefs.GetBool(Keys.ShowFocusOverlayControls) ?? true;
        _speakerEnabled = _prefs.GetBool(Keys.SpeakerEnabled) ?? false;
        _snapshotDestination = (SnapshotDestination)(_prefs.GetInt(Keys.SnapshotDestination) ?? 0);
        _snapshotFolder = _prefs.GetString(Keys.SnapshotFolder);
        _activeProfileId = _prefs.GetString(Keys.ActiveProfileId) ?? DefaultProfileId;
        LoadAlerts();
        MigrateLayoutProfilesIfNeeded();
        _sites = LoadSites();
    }

    // MARK: - Sites (the UniFi consoles QuickProtect streams from)

    /// <summary>Secret-store account names (the legacy site's; others get a ".&lt;siteId&gt;" suffix).</summary>
    public static class SecretKeys
    {
        public const string ApiKey = Keys.ApiKey;
        public const string Username = Keys.Username;
        public const string Password = Keys.Password;
    }

    private List<ControllerSite> _sites;

    /// <summary>
    /// Every configured console, in display order. Cameras from all of them
    /// share one grid and one set of layout profiles. Never empty: a fresh
    /// install gets one blank site so onboarding has something to fill in.
    /// </summary>
    public IReadOnlyList<ControllerSite> Sites => _sites;

    /// <summary>A site was added or removed (<see cref="Sites"/> is already updated).</summary>
    public event EventHandler? SitesChanged;

    /// <summary>More than one console is configured, so the UI labels cameras by site.</summary>
    public bool HasMultipleSites => _sites.Count > 1;

    public ControllerSite? Site(string id) => _sites.FirstOrDefault(s => s.Id == id);

    /// <summary>Adds an empty site at the end of the list and returns it.</summary>
    public ControllerSite AddSite(string name = "")
    {
        var site = MakeSite(Guid.NewGuid().ToString(), name, "");
        _sites = _sites.Append(site).ToList();
        PersistSites();
        SitesChanged?.Invoke(this, EventArgs.Empty);
        Raise(nameof(Sites));
        return site;
    }

    /// <summary>Removes a site and its secrets. The last site can't be removed.</summary>
    public void RemoveSite(string id)
    {
        if (_sites.Count <= 1 || Site(id) is not { } site) return;
        _sites = _sites.Where(s => s.Id != id).ToList();
        site.OnListChange = null;
        site.RemoveSecrets();
        PersistSites();
        var seeded = SeededSiteIds();
        if (seeded.Remove(id)) _prefs.SetJson(Keys.SeededSites, seeded.OrderBy(x => x).ToList());
        SitesChanged?.Invoke(this, EventArgs.Empty);
        Raise(nameof(Sites));
    }

    private List<ControllerSite> LoadSites()
    {
        var stored = _prefs.GetJson<List<Dictionary<string, string>>>(Keys.Sites) ?? new();
        var list = stored
            .Where(e => e.ContainsKey("id"))
            .Select(e => MakeSite(e["id"], e.GetValueOrDefault("name") ?? "", e.GetValueOrDefault("address") ?? "",
                e.GetValueOrDefault("consoleID") is { } consoleId ? UnifiPortal.Link(consoleId) : ""))
            .ToList();
        if (list.Count == 0)
        {
            // Pre-multi-site install (or a fresh one): the configured controller
            // becomes the legacy site, which keeps its secret accounts. Its
            // cameras already sit in every profile, so it counts as seeded.
            list.Add(MakeSite(ControllerSite.LegacyId, "", _prefs.GetString(Keys.IpAddress) ?? ""));
            MarkSiteSeeded(ControllerSite.LegacyId);
            _sites = list;
            PersistSites();
        }
        return list;
    }

    private ControllerSite MakeSite(string id, string name, string address, string consoleLink = "")
    {
        var site = new ControllerSite(id, name, address, consoleLink, _secrets,
            LoadSecret(ControllerSite.Account(Keys.ApiKey, id)),
            LoadSecret(ControllerSite.Account(Keys.Username, id)),
            LoadSecret(ControllerSite.Account(Keys.Password, id)));
        site.OnListChange = PersistSites;
        return site;
    }

    /// <summary>
    /// Writes the site list (no secrets). The legacy site's address is also
    /// mirrored to the pre-multi-site key, so a downgrade keeps that console.
    /// </summary>
    private void PersistSites()
    {
        _prefs.SetJson(Keys.Sites, _sites.Select(s => s.ListEntry()).ToList());
        if (_sites.FirstOrDefault(s => s.Id == ControllerSite.LegacyId) is { } legacy)
            _prefs.SetString(Keys.IpAddress, legacy.IpAddress);
    }

    // MARK: - Links into the Protect web UI

    private BrowserTarget _browserTarget;
    /// <summary>Whether links into the Protect web UI open at the console's local address
    /// (default) or at unifi.ui.com (see <see cref="ProtectUrl"/>).</summary>
    public BrowserTarget BrowserTarget
    {
        get => _browserTarget;
        set { _browserTarget = value; _prefs.SetString(Keys.BrowserTarget, value.RawValue()); Raise(); }
    }

    /// <summary>
    /// The browser link to <paramref name="page"/> on <paramref name="site"/>,
    /// following <see cref="BrowserTarget"/>. A site without a console link uses
    /// its local address; null if it has none. Every link into the web UI comes
    /// from here.
    /// </summary>
    public string? ProtectUrl(ProtectWebPage page, ControllerSite site)
    {
        if (BrowserTarget == BrowserTarget.UnifiPortal && site.ConsoleId is { } consoleId)
            return $"{UnifiPortal.Link(consoleId)}/{page.Path}";
        return ControllerAddress.Parse(site.IpAddress) is { } address ? $"{address.HttpsBase}/{page.Path}" : null;
    }

    // MARK: Profile seeding for a newly added site

    public HashSet<string> SeededSiteIds()
        => (_prefs.GetJson<List<string>>(Keys.SeededSites) ?? new()).ToHashSet();

    public void MarkSiteSeeded(string id)
    {
        var seeded = SeededSiteIds();
        if (!seeded.Add(id)) return;
        _prefs.SetJson(Keys.SeededSites, seeded.OrderBy(x => x).ToList());
    }

    /// <summary>
    /// The first time a newly added site's cameras arrive, they stay visible in
    /// the active profile only: every other profile gets them hidden, so a
    /// curated layout doesn't suddenly grow by a whole site. Cameras the site
    /// gains later behave like any new camera (visible everywhere). Returns
    /// true when it seeded.
    /// </summary>
    public bool SeedSiteCamerasIfNeeded(string siteId, IReadOnlyCollection<string> cameraIds)
    {
        if (cameraIds.Count == 0 || SeededSiteIds().Contains(siteId)) return false;
        var all = AllLayouts();
        foreach (var profile in Profiles().Where(p => p.Id != ActiveProfile.Id))
        {
            var content = all.TryGetValue(profile.Id, out var c) ? c : new ProfileContent();
            foreach (var id in cameraIds)
                if (!content.hidden.Contains(id)) content.hidden.Add(id);
            all[profile.Id] = content;
        }
        _prefs.SetJson(Keys.ProfileLayout, all);
        MarkSiteSeeded(siteId);
        Raise(nameof(IsHidden));
        return true;
    }

    /// <summary>Bounds and default (seconds) for <see cref="StreamKeepAliveSeconds"/>.</summary>
    public const int StreamKeepAliveMin = 0;
    public const int StreamKeepAliveMax = 60;
    public const int StreamKeepAliveDefault = 10;

    /// <summary>Clamps a stored keep-alive value into the supported range. Pure, so the
    /// bounds are unit-testable without touching preferences.</summary>
    public static int ClampStreamKeepAlive(int value)
        => Math.Clamp(value, StreamKeepAliveMin, StreamKeepAliveMax);

    private int _streamKeepAliveSeconds;
    /// <summary>How long streams stay connected after the panel closes (0 = tear down
    /// immediately), so a quick reopen shows video instantly.</summary>
    public int StreamKeepAliveSeconds
    {
        get => _streamKeepAliveSeconds;
        set
        {
            _streamKeepAliveSeconds = ClampStreamKeepAlive(value);
            _prefs.SetInt(Keys.StreamKeepAliveSeconds, _streamKeepAliveSeconds);
            Raise();
        }
    }

    private bool _pauseDecodeWhileClosed;
    /// <summary>Whether kept-alive streams stop decoding while the panel is hidden during the
    /// keep-alive grace: streams stay connected (instant reopen) but the CPU drops
    /// to network-only. Only consulted when <see cref="StreamKeepAliveSeconds"/> &gt; 0.</summary>
    public bool PauseDecodeWhileClosed
    {
        get => _pauseDecodeWhileClosed;
        set { _pauseDecodeWhileClosed = value; _prefs.SetBool(Keys.PauseDecodeWhileClosed, value); Raise(); }
    }

    private bool _keepPanelOpen;
    /// <summary>Whether the camera panel stays open until closed explicitly (its ✕, the
    /// tray icon, the hotkey, Escape) instead of hiding when focus moves elsewhere. A kept-open
    /// panel reopens where it was left (<see cref="PanelPosition"/>). Hyprland's overlay mode
    /// behaves this way regardless. Default off; macOS <c>keepPanelOpen</c>.</summary>
    public bool KeepPanelOpen
    {
        get => _keepPanelOpen;
        set { _keepPanelOpen = value; _prefs.SetBool(Keys.KeepPanelOpen, value); Raise(); }
    }

    private bool _panelAlwaysOnTop;
    /// <summary>Whether a kept-open panel stays in front of other apps' windows, or can be
    /// covered by them like an ordinary window. Without <see cref="KeepPanelOpen"/> it has no
    /// effect. Default on.</summary>
    public bool PanelAlwaysOnTop
    {
        get => _panelAlwaysOnTop;
        set { _panelAlwaysOnTop = value; _prefs.SetBool(Keys.PanelAlwaysOnTop, value); Raise(); }
    }

    private bool _shapePanelToGrid;
    /// <summary>Whether the panel takes the shape of the grid (Fit and One Large Camera), so no
    /// empty bars remain around the cameras. Default on.</summary>
    public bool ShapePanelToGrid
    {
        get => _shapePanelToGrid;
        set { _shapePanelToGrid = value; _prefs.SetBool(Keys.ShapePanelToGrid, value); Raise(); }
    }

    private bool _highlightActivity;
    /// <summary>Whether tiles are outlined while their camera reports motion, a detection or a
    /// doorbell ring. Default on.</summary>
    public bool HighlightActivity
    {
        get => _highlightActivity;
        set { _highlightActivity = value; _prefs.SetBool(Keys.HighlightActivity, value); Raise(); }
    }

    private string? _wallMonitorDisplay;
    /// <summary>The display showing the grid as a wall monitor (the platform's name for it), or
    /// null when that mode is off. Resumed at launch.</summary>
    public string? WallMonitorDisplay
    {
        get => _wallMonitorDisplay;
        set
        {
            _wallMonitorDisplay = value;
            if (value == null) _prefs.Remove(Keys.WallMonitorDisplay); else _prefs.SetString(Keys.WallMonitorDisplay, value);
            Raise();
        }
    }

    // MARK: - Appearance / behavior

    public enum AppearanceMode { Auto = 0, Light = 1, Dark = 2 }
    public enum SnapshotDestination { Clipboard = 0, Folder = 1 }

    private AppearanceMode _appearance;
    public AppearanceMode Appearance
    {
        get => _appearance;
        set { _appearance = value; _prefs.SetInt(Keys.Appearance, (int)value); Raise(); }
    }

    private string _accentColorHex;
    public string AccentColorHex
    {
        get => _accentColorHex;
        set { _accentColorHex = value; _prefs.SetString(Keys.AccentColorHex, value); Raise(); }
    }

    /// <summary>UI language code (e.g. "de"), or null/"" for the OS default.</summary>
    public string? LanguageOverride
    {
        get => _prefs.GetString(Keys.Language);
        set { if (string.IsNullOrEmpty(value)) _prefs.Remove(Keys.Language); else _prefs.SetString(Keys.Language, value); Raise(); }
    }

    private bool _hasCompletedOnboarding;
    public bool HasCompletedOnboarding
    {
        get => _hasCompletedOnboarding;
        set { _hasCompletedOnboarding = value; _prefs.SetBool(Keys.HasCompletedOnboarding, value); Raise(); }
    }

    private bool _showFocusOverlayControls;
    public bool ShowFocusOverlayControls
    {
        get => _showFocusOverlayControls;
        set { _showFocusOverlayControls = value; _prefs.SetBool(Keys.ShowFocusOverlayControls, value); Raise(); }
    }

    private bool _speakerEnabled;
    public bool SpeakerEnabled
    {
        get => _speakerEnabled;
        set { _speakerEnabled = value; _prefs.SetBool(Keys.SpeakerEnabled, value); Raise(); }
    }

    private SnapshotDestination _snapshotDestination;
    public SnapshotDestination SnapshotDest
    {
        get => _snapshotDestination;
        set { _snapshotDestination = value; _prefs.SetInt(Keys.SnapshotDestination, (int)value); Raise(); }
    }

    private string? _snapshotFolder;
    /// <summary>Plain folder path (Windows/Linux have no security-scoped bookmarks).</summary>
    public string? SnapshotFolder
    {
        get => _snapshotFolder;
        set { _snapshotFolder = value; if (value == null) _prefs.Remove(Keys.SnapshotFolder); else _prefs.SetString(Keys.SnapshotFolder, value); Raise(); }
    }

    public bool LaunchAtLogin
    {
        get => LaunchManager.IsEnabled;
        set { LaunchManager.SetEnabled(value); Raise(); }
    }

    public bool HasShownAutoStartPrompt
    {
        get => _prefs.GetBool(Keys.AutoStartPromptShown) ?? false;
        set => _prefs.SetBool(Keys.AutoStartPromptShown, value);
    }

    /// <summary>Camera-panel size per layout profile (macOS persists per-profile panel geometry).</summary>
    public (double Width, double Height)? PanelSize()
    {
        var dict = _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.PanelSize);
        if (dict != null && dict.TryGetValue(ActiveProfileId, out var s)
            && s.TryGetValue("w", out var w) && s.TryGetValue("h", out var h) && w > 0 && h > 0)
            return (w, h);
        return null;
    }

    public void SetPanelSize(double width, double height)
    {
        if (width <= 0 || height <= 0) return;
        var dict = _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.PanelSize) ?? new();
        dict[ActiveProfileId] = new() { ["w"] = width, ["h"] = height };
        _prefs.SetJson(Keys.PanelSize, dict);
    }

    /// <summary>
    /// Where the user last left the camera panel, in screen pixels — used where
    /// the panel is a movable window rather than anchored to the tray
    /// (<see cref="KeepPanelOpen"/>). Hyprland's overlay mode has a place per
    /// display instead (<see cref="PanelPositionOn"/>).
    /// </summary>
    public (int X, int Y)? PanelPosition()
    {
        var p = _prefs.GetJson<Dictionary<string, int>>(Keys.PanelPosition);
        return p != null && p.TryGetValue("x", out var x) && p.TryGetValue("y", out var y) ? (x, y) : null;
    }

    public void SetPanelPosition(int x, int y)
        => _prefs.SetJson(Keys.PanelPosition, new Dictionary<string, int> { ["x"] = x, ["y"] = y });

    /// <summary>
    /// Where the user last left the panel on that display, for Hyprland's overlay
    /// mode, which opens it on the focused one. Kept in pixels from the display's
    /// own corner (<paramref name="bounds"/>): where that is among the other
    /// displays changes as they come and go. The single position from before
    /// counts for the display it is on, until there is one kept this way.
    /// </summary>
    public (int X, int Y)? PanelPositionOn(string display, GridRect bounds)
    {
        var all = PanelPositions();
        if (all.TryGetValue(display, out var p) && p != null && p.TryGetValue("x", out var x) && p.TryGetValue("y", out var y))
            return ((int)bounds.X + x, (int)bounds.Y + y);
        if (all.Count > 0 || PanelPosition() is not { } old
            || old.X < bounds.X || old.X >= bounds.Right || old.Y < bounds.Y || old.Y >= bounds.Bottom) return null;
        SetPanelPositionOn(display, bounds, old.X, old.Y);
        return old;
    }

    public void SetPanelPositionOn(string display, GridRect bounds, int x, int y)
    {
        var all = PanelPositions();
        all[display] = new() { ["x"] = x - (int)bounds.X, ["y"] = y - (int)bounds.Y };
        _prefs.SetJson(Keys.PanelPositions, all);
    }

    private Dictionary<string, Dictionary<string, int>> PanelPositions()
        => _prefs.GetJson<Dictionary<string, Dictionary<string, int>>>(Keys.PanelPositions) ?? new();

    // MARK: - Stream quality (global + per-camera)

    private StreamQuality _defaultStreamQuality;
    public StreamQuality DefaultStreamQuality
    {
        get => _defaultStreamQuality;
        set { _defaultStreamQuality = value; _prefs.SetString(Keys.DefaultStreamQuality, value.RawValue()); Raise(); }
    }

    public StreamQuality? StreamQualityFor(string id)
        => StreamQualityExtensions.FromRawValue(GetStringMap(Keys.CameraStreamQualities).GetValueOrDefault(id));

    public void SetStreamQuality(StreamQuality? quality, string id)
    {
        var map = GetStringMap(Keys.CameraStreamQualities);
        if (quality is { } q) map[id] = q.RawValue(); else map.Remove(id);
        _prefs.SetJson(Keys.CameraStreamQualities, map);
    }

    public StreamQuality EffectiveStreamQuality(string id) => StreamQualityFor(id) ?? DefaultStreamQuality;

    // MARK: - Per-camera fill mode (fit vs. fill the focus frame)

    /// <summary>true = fill (crop), false = fit, null = never set (caller defaults to fit).</summary>
    public bool? CameraFillMode(string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.CameraFillModes);
        return dict != null && dict.TryGetValue(id, out var v) ? v : null;
    }

    public void SetCameraFillMode(bool fill, string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.CameraFillModes) ?? new();
        dict[id] = fill;
        _prefs.SetJson(Keys.CameraFillModes, dict);
    }

    // MARK: - Per-camera secondary-lens picture-in-picture

    /// <summary>Whether the secondary-lens PiP is shown in focus. Defaults to true.</summary>
    public bool ShowsSecondaryLensPip(string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.SecondaryLensPip);
        return dict != null && dict.TryGetValue(id, out var v) ? v : true;
    }

    public void SetShowsSecondaryLensPip(bool on, string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.SecondaryLensPip) ?? new();
        dict[id] = on;
        _prefs.SetJson(Keys.SecondaryLensPip, dict);
        Raise(nameof(ShowsSecondaryLensPip));
    }

    /// <summary>Whether the secondary-lens PiP is also shown on the camera's grid
    /// tile (not just the focus view). Defaults to false: a grid PiP is tiny and
    /// keeps a second server-side stream running whenever the grid is visible.</summary>
    public bool ShowsSecondaryLensPipInGrid(string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.SecondaryLensPipGrid);
        return dict != null && dict.TryGetValue(id, out var v) && v;
    }

    public void SetShowsSecondaryLensPipInGrid(bool on, string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, bool>>(Keys.SecondaryLensPipGrid) ?? new();
        dict[id] = on;
        _prefs.SetJson(Keys.SecondaryLensPipGrid, dict);
        Raise(nameof(ShowsSecondaryLensPipInGrid));
    }

    // MARK: - Layout profiles

    public const string DefaultProfileId = "default";
    public string DefaultProfileName => "Default";

    public sealed record LayoutProfile(string Id, string Name);

    private string _activeProfileId;
    public string ActiveProfileId
    {
        get => _activeProfileId;
        set
        {
            if (_activeProfileId == value) return;
            _activeProfileId = value;
            _prefs.SetString(Keys.ActiveProfileId, value);
            Raise();
        }
    }

    public IReadOnlyList<LayoutProfile> Profiles()
    {
        var raw = _prefs.GetJson<List<Dictionary<string, string>>>(Keys.Profiles) ?? new();
        var list = raw.Where(d => d.ContainsKey("id") && d.ContainsKey("name"))
                      .Select(d => new LayoutProfile(d["id"], d["name"])).ToList();
        return list.Count == 0 ? new List<LayoutProfile> { new(DefaultProfileId, DefaultProfileName) } : list;
    }

    public LayoutProfile ActiveProfile
    {
        get { var all = Profiles(); return all.FirstOrDefault(p => p.Id == ActiveProfileId) ?? all[0]; }
    }

    private void SaveProfiles(IEnumerable<LayoutProfile> list)
    {
        _prefs.SetJson(Keys.Profiles, list.Select(p => new Dictionary<string, string> { ["id"] = p.Id, ["name"] = p.Name }).ToList());
        Raise(nameof(Profiles));
    }

    /// <summary>Stored content for a profile: order / sizes / hidden / mode / featured.</summary>
    private sealed class ProfileContent
    {
        public List<string> order { get; set; } = new();
        public Dictionary<string, int> sizes { get; set; } = new();
        public List<string> hidden { get; set; } = new();
        /// <summary><see cref="GridMode"/> raw value; null in a profile saved before modes existed.</summary>
        public string? mode { get; set; }
        /// <summary>The large camera in <see cref="GridMode.Featured"/>; null = the first one.</summary>
        public string? featured { get; set; }
    }

    private Dictionary<string, ProfileContent> AllLayouts()
        => _prefs.GetJson<Dictionary<string, ProfileContent>>(Keys.ProfileLayout) ?? new();

    private ProfileContent Layout(string id)
        => AllLayouts().TryGetValue(id, out var c) ? c : new ProfileContent();

    private void SaveLayout(string id, ProfileContent content)
    {
        var all = AllLayouts();
        all[id] = content;
        _prefs.SetJson(Keys.ProfileLayout, all);
    }

    public void SwitchProfile(string id)
    {
        if (!Profiles().Any(p => p.Id == id)) return;
        ActiveProfileId = id;
        LayoutProfileChanged?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? LayoutProfileChanged;

    public string CreateProfile(string name)
    {
        var newId = Guid.NewGuid().ToString();
        SaveLayout(newId, Layout(ActiveProfileId));
        SaveProfiles(Profiles().Append(new LayoutProfile(newId, name)));
        SwitchProfile(newId);
        return newId;
    }

    public void RenameProfile(string id, string name)
    {
        var list = Profiles().ToList();
        var idx = list.FindIndex(p => p.Id == id);
        if (idx < 0) return;
        list[idx] = list[idx] with { Name = name };
        SaveProfiles(list);
    }

    public void DeleteProfile(string id)
    {
        var list = Profiles().ToList();
        if (list.Count <= 1) return;
        var idx = list.FindIndex(p => p.Id == id);
        if (idx < 0) return;
        list.RemoveAt(idx);
        var all = AllLayouts();
        all.Remove(id);
        _prefs.SetJson(Keys.ProfileLayout, all);
        SaveProfiles(list);
        if (ActiveProfileId == id) SwitchProfile(list[0].Id);
    }

    // MARK: - Camera order / size / visibility (per active profile)

    public IReadOnlyList<string> CameraOrder() => Layout(ActiveProfileId).order;

    public void SetCameraOrder(IEnumerable<string> ids)
    {
        var c = Layout(ActiveProfileId); c.order = ids.ToList(); SaveLayout(ActiveProfileId, c);
        Raise(nameof(CameraOrder));
    }

    public IReadOnlyList<Camera> OrderedCameras(IReadOnlyList<Camera> cameras)
    {
        var order = CameraOrder();
        if (order.Count == 0) return cameras;
        var index = order.Select((id, i) => (id, i)).ToDictionary(t => t.id, t => t.i);
        return cameras.OrderBy(c => index.TryGetValue(c.Id, out var i) ? i : int.MaxValue).ToList();
    }

    public enum CameraSize { Small = 1, Medium = 2, Large = 4 }

    public CameraSize? SizeFor(string id)
        => Layout(ActiveProfileId).sizes.TryGetValue(id, out var v) ? (CameraSize)v : null;

    public void SetSize(CameraSize? size, string id)
    {
        var c = Layout(ActiveProfileId);
        if (size is { } s) c.sizes[id] = (int)s; else c.sizes.Remove(id);
        SaveLayout(ActiveProfileId, c);
        Raise(nameof(SizeFor));
    }

    public bool IsHidden(string id) => Layout(ActiveProfileId).hidden.Contains(id);

    public void SetHidden(bool hidden, string id)
    {
        var c = Layout(ActiveProfileId);
        if (hidden) { if (!c.hidden.Contains(id)) c.hidden.Add(id); }
        else c.hidden.RemoveAll(x => x == id);
        SaveLayout(ActiveProfileId, c);
        Raise(nameof(IsHidden));
    }

    public IReadOnlyList<Camera> VisibleCameras(IReadOnlyList<Camera> cameras)
        => cameras.Where(c => !IsHidden(c.Id)).ToList();

    public void AddHiddenCamera(string id, IReadOnlyList<string> visibleOrder)
    {
        SetHidden(false, id);
        var order = visibleOrder.Where(x => x != id).ToList();
        order.Add(id);
        SetCameraOrder(order);
    }

    // MARK: - Grid mode (per active profile)

    /// <summary>
    /// The active profile's arrangement. A profile saved before modes existed
    /// has none until <see cref="SeedGridModesIfNeeded"/> runs;
    /// <paramref name="visible"/> decides meanwhile.
    /// </summary>
    public GridMode GridModeFor(IEnumerable<Camera> visible)
    {
        var content = Layout(ActiveProfileId);
        return GridModeExtensions.FromRawValue(content.mode) ?? InferredGridMode(content, visible.Select(c => c.Id));
    }

    public void SetGridMode(GridMode mode)
    {
        var c = Layout(ActiveProfileId);
        c.mode = mode.RawValue();
        SaveLayout(ActiveProfileId, c);
        Raise(nameof(GridModeFor));
    }

    /// <summary>
    /// A layout that mixes sizes was arranged on purpose and keeps them. One
    /// where every camera has the same size carries no such intent (often it is
    /// a failed attempt to make them fit), so it gets Fit.
    /// </summary>
    private static GridMode InferredGridMode(ProfileContent content, IEnumerable<string> visibleIds)
        => visibleIds.Select(id => content.sizes.GetValueOrDefault(id, (int)CameraSize.Medium)).Distinct().Count() > 1
            ? GridMode.Custom : GridMode.Fit;

    /// <summary>
    /// Settles the mode of every profile that has none, once its cameras are
    /// known, so later size or visibility changes don't flip it. Call it only
    /// with the complete camera list.
    /// </summary>
    public void SeedGridModesIfNeeded(IReadOnlyCollection<string> cameraIds)
    {
        if (cameraIds.Count == 0) return;
        var all = AllLayouts();
        var changed = false;
        foreach (var profile in Profiles())
        {
            var content = all.TryGetValue(profile.Id, out var c) ? c : new ProfileContent();
            if (GridModeExtensions.FromRawValue(content.mode) != null) continue;
            content.mode = InferredGridMode(content, cameraIds.Where(id => !content.hidden.Contains(id))).RawValue();
            all[profile.Id] = content;
            changed = true;
        }
        if (changed) _prefs.SetJson(Keys.ProfileLayout, all);
    }

    /// <summary>The large camera in <see cref="GridMode.Featured"/>; null means the first one.</summary>
    public string? FeaturedCameraId() => Layout(ActiveProfileId).featured;

    /// <summary>Makes <paramref name="id"/> the large camera and switches the profile to that mode.</summary>
    public void SetFeaturedCamera(string id)
    {
        var c = Layout(ActiveProfileId);
        c.featured = id;
        SaveLayout(ActiveProfileId, c);
        SetGridMode(GridMode.Featured);
    }

    /// <summary>What the grid shows for <paramref name="cameras"/> (already filtered and ordered).</summary>
    /// <param name="mode">Overrides the mode, for a grid that is only a search result.</param>
    public GridLayout GridLayoutFor(IReadOnlyList<Camera> cameras, GridSize viewport, GridMode? mode = null)
        => new(cameras.Select(c => new GridLayout.Item(c.Id, CachedAspectRatio(c.Id) ?? 16.0 / 9.0,
                   (int)(SizeFor(c.Id) ?? CameraSize.Medium))).ToList(),
               mode ?? GridModeFor(cameras), viewport, FeaturedCameraId());

    // MARK: - Pinned floating windows (global)

    public sealed record PinnedCameraState(string CameraId, double? X, double? Y, double? W, double? H);

    private Dictionary<string, Dictionary<string, double>> PinnedRaw()
        => _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.PinnedCameras) ?? new();

    /// <summary>Where each camera's window was when it was last unpinned.</summary>
    private Dictionary<string, Dictionary<string, double>> PinnedLastFrames()
        => _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.PinnedLastFrames) ?? new();

    public IReadOnlyList<PinnedCameraState> PinnedCameras()
        => PinnedRaw().Select(kv =>
        {
            var d = kv.Value;
            var w = d.GetValueOrDefault("w");
            var h = d.GetValueOrDefault("h");
            return w > 0 && h > 0
                ? new PinnedCameraState(kv.Key, d.GetValueOrDefault("x"), d.GetValueOrDefault("y"), w, h)
                : new PinnedCameraState(kv.Key, null, null, null, null);
        }).ToList();

    public bool IsPinned(string id) => PinnedRaw().ContainsKey(id);

    /// <param name="frame">Without one the window reopens where it was when the
    /// camera was last unpinned; a camera never pinned before has no frame yet.</param>
    public void SetPinned(string id, (double x, double y, double w, double h)? frame = null)
    {
        var all = PinnedRaw();
        all[id] = frame is { } f
            ? new() { ["x"] = f.x, ["y"] = f.y, ["w"] = f.w, ["h"] = f.h }
            : PinnedLastFrames().GetValueOrDefault(id) ?? new();
        _prefs.SetJson(Keys.PinnedCameras, all);
        Raise(nameof(PinnedCameras));
    }

    public void RemovePinned(string id)
    {
        var all = PinnedRaw();
        if (!all.Remove(id, out var removed)) return;
        _prefs.SetJson(Keys.PinnedCameras, all);
        if (removed.Count > 0)
        {
            var last = PinnedLastFrames();
            last[id] = removed;
            _prefs.SetJson(Keys.PinnedLastFrames, last);
        }
        Raise(nameof(PinnedCameras));
    }

    // MARK: - Cached aspect ratios

    public double? CachedAspectRatio(string id)
    {
        var dict = _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.VideoDimensions);
        if (dict != null && dict.TryGetValue(id, out var dims)
            && dims.TryGetValue("w", out var w) && dims.TryGetValue("h", out var h) && w > 0 && h > 0)
            return w / h;
        return null;
    }

    public void CacheVideoDimensions(double width, double height, string id)
    {
        if (width <= 0 || height <= 0) return;
        var previous = CachedAspectRatio(id) ?? 16.0 / 9.0;
        var dict = _prefs.GetJson<Dictionary<string, Dictionary<string, double>>>(Keys.VideoDimensions) ?? new();
        dict[id] = new() { ["w"] = width, ["h"] = height };
        _prefs.SetJson(Keys.VideoDimensions, dict);
        // The grid is laid out from these shapes; tiers of one camera differ by
        // a pixel or so, which must not shift every tile.
        var aspect = width / height;
        if (Math.Abs(aspect - previous) > 0.03 * aspect) Raise(nameof(CachedAspectRatio));
    }

    // MARK: - Global hotkey (stored generically; the platform layer maps to native codes)

    public (int keyCode, int modifiers)? GlobalHotkey()
        => _prefs.Contains(Keys.HotkeyCode)
            ? (_prefs.GetInt(Keys.HotkeyCode) ?? 0, _prefs.GetInt(Keys.HotkeyMods) ?? 0)
            : null;

    public void SetGlobalHotkey(int keyCode, int modifiers)
    {
        _prefs.SetInt(Keys.HotkeyCode, keyCode);
        _prefs.SetInt(Keys.HotkeyMods, modifiers);
        Raise(nameof(GlobalHotkey));
    }

    public void ClearGlobalHotkey()
    {
        _prefs.Remove(Keys.HotkeyCode);
        _prefs.Remove(Keys.HotkeyMods);
        Raise(nameof(GlobalHotkey));
    }

    // MARK: - Helpers

    private Dictionary<string, string> GetStringMap(string key)
        => _prefs.GetJson<Dictionary<string, string>>(key) ?? new();

    private string LoadSecret(string account)
    {
        var value = _secrets.Get(account);
        if (!string.IsNullOrEmpty(value)) return value;
        // Migrate any legacy plaintext value left in prefs into the secret store.
        var legacy = _prefs.GetString(account);
        if (!string.IsNullOrEmpty(legacy))
        {
            _secrets.Set(account, legacy);
            _prefs.Remove(account);
            return legacy;
        }
        return "";
    }

    /// <summary>One-time migration of pre-profiles layout into a built-in "Default" profile.</summary>
    private void MigrateLayoutProfilesIfNeeded()
    {
        if (_prefs.Contains(Keys.Profiles)) return;
        var content = new ProfileContent();
        var legacyHidden = _prefs.GetJson<List<string>>(Keys.HiddenCameras);
        if (legacyHidden is { Count: > 0 }) content.hidden = legacyHidden;

        var all = AllLayouts();
        all[DefaultProfileId] = content;
        _prefs.SetJson(Keys.ProfileLayout, all);
        _prefs.SetJson(Keys.Profiles, new List<Dictionary<string, string>>
        {
            new() { ["id"] = DefaultProfileId, ["name"] = DefaultProfileName }
        });
        _prefs.SetString(Keys.ActiveProfileId, DefaultProfileId);
        _prefs.Remove(Keys.HiddenCameras);
    }

    // MARK: - Keys (kept identical to the macOS app's UserDefaults keys)

    private static class Keys
    {
        public const string IpAddress = "unifi.ipAddress";
        public const string ApiKey = "unifi.apiKey";
        // "unifi.usePlainRtsp" retired: the Integration API's stream tokens are
        // only valid on rtsps://:7441, so a plain-RTSP mode can't exist for
        // these on-demand streams (see the macOS ProtectService.toPlayableURL
        // note). Old preference files may still carry the key; it's ignored.
        public const string StreamKeepAliveSeconds = "unifi.streamKeepAliveSeconds";
        public const string PauseDecodeWhileClosed = "unifi.pauseDecodeWhileClosed";
        public const string KeepPanelOpen = "unifi.keepPanelOpen";
        public const string PanelAlwaysOnTop = "unifi.panelAlwaysOnTop";
        public const string ShapePanelToGrid = "unifi.shapePanelToGrid";
        public const string HighlightActivity = "unifi.highlightActivity";
        public const string BrowserTarget = "unifi.browserTarget";
        public const string WallMonitorDisplay = "unifi.wallMonitorDisplay";
        public const string HiddenCameras = "unifi.hiddenCameras";
        public const string Profiles = "unifi.profiles";
        public const string ProfileLayout = "unifi.profileLayout";
        public const string ActiveProfileId = "unifi.activeProfileID";
        public const string VideoDimensions = "unifi.videoDimensions";
        public const string HotkeyCode = "unifi.hotkeyCode";
        public const string HotkeyMods = "unifi.hotkeyMods";
        public const string Username = "unifi.username";
        public const string Password = "unifi.password";
        public const string AutoStartPromptShown = "unifi.autoStartPromptShown";
        public const string PanelSize = "unifi.panelSize";
        public const string PanelPosition = "unifi.panelPosition";
        public const string PanelPositions = "unifi.panelPositions";
        public const string Appearance = "unifi.appearance";
        public const string AccentColorHex = "unifi.accentColorHex";
        public const string Language = "unifi.language";
        public const string HasCompletedOnboarding = "unifi.hasCompletedOnboarding";
        public const string ShowFocusOverlayControls = "unifi.showFocusOverlayControls";
        public const string SpeakerEnabled = "unifi.speakerEnabled";
        public const string SnapshotDestination = "unifi.snapshotDestination";
        public const string SnapshotFolder = "unifi.snapshotFolder";
        public const string DefaultStreamQuality = "unifi.defaultStreamQuality";
        public const string CameraStreamQualities = "unifi.cameraStreamQualities";
        public const string CameraFillModes = "unifi.cameraFillModes";
        public const string SecondaryLensPip = "unifi.secondaryLensPip";
        public const string SecondaryLensPipGrid = "unifi.secondaryLensPipGrid";
        public const string PinnedCameras = "unifi.pinnedCameras";
        public const string PinnedLastFrames = "unifi.pinnedLastFrames";
        public const string Sites = "unifi.sites";
        public const string SeededSites = "unifi.seededSites";
    }
}
