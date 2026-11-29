using System.Text.Json.Serialization;

namespace BasisPM.Core.Models;

public sealed class UserSettings
{
    [JsonPropertyName("installs")]
    public List<string> Installs { get; set; } = new();

    // Human-friendly alias per install, keyed by repo-root path.
    [JsonPropertyName("installAliases")]
    public Dictionary<string, string> InstallAliases { get; set; } = new();

    // When each project joined the list and when it was last opened in Unity, keyed by repo-root path.
    [JsonPropertyName("installAdded")]
    public Dictionary<string, DateTimeOffset> InstallAdded { get; set; } = new();

    [JsonPropertyName("installOpened")]
    public Dictionary<string, DateTimeOffset> InstallOpened { get; set; } = new();

    [JsonPropertyName("projectSort")]
    public string? ProjectSort { get; set; }

    [JsonPropertyName("projectSortDescending")]
    public bool? ProjectSortDescending { get; set; }

    [JsonPropertyName("packageSort")]
    public string? PackageSort { get; set; }

    [JsonPropertyName("packageSortDescending")]
    public bool? PackageSortDescending { get; set; }

    [JsonPropertyName("catalogUrl")]
    public string CatalogUrl { get; set; } = "";

    // Additional, user-added catalog URLs. These are UNOFFICIAL (not vetted by BasisVR): their
    // packages are merged into the list and badged as such, and can never override an official
    // package id (the Basis catalog above always wins a conflict).
    [JsonPropertyName("extraCatalogUrls")]
    public List<string> ExtraCatalogUrls { get; set; } = new();

    [JsonPropertyName("unityHubPath")]
    public string? UnityHubPath { get; set; }

    // Unity editors the user added by hand (pointed at a folder) — the path lets people without
    // Unity Hub still open projects. Merged with the Hub-detected editors in the Unity tab.
    [JsonPropertyName("manualEditors")]
    public List<ManualUnityEditor> ManualEditors { get; set; } = new();

    // The Local Changes tab is hidden until the user opts in.
    [JsonPropertyName("showLocalChanges")]
    public bool ShowLocalChanges { get; set; }

    // Whether we've already offered a desktop shortcut on first run (so we only ask once).
    [JsonPropertyName("askedDesktopShortcut")]
    public bool AskedDesktopShortcut { get; set; }

    // Opt into the prerelease update channel — frequent, experimental builds that may be broken.
    [JsonPropertyName("prereleaseUpdates")]
    public bool PrereleaseUpdates { get; set; }

    // Ids of announcements the user has already seen (drives the unread badge on the nav).
    [JsonPropertyName("seenAnnouncementIds")]
    public List<string> SeenAnnouncementIds { get; set; } = new();

    // Reminders the user set on community events, keyed by event id.
    [JsonPropertyName("eventReminders")]
    public Dictionary<string, EventReminder> EventReminders { get; set; } = new();

    // Whether the operating system may show event reminders while the app is closed. Null = not asked yet.
    [JsonPropertyName("osEventReminders")]
    public bool? OsEventReminders { get; set; }

    // Event reminders currently registered with the operating system: event id to what each was registered from.
    [JsonPropertyName("scheduledEventReminders")]
    public Dictionary<string, string> ScheduledEventReminders { get; set; } = new();

    // UI language code (e.g. "en", "ja", "zh-Hans"). Null/blank = English.
    [JsonPropertyName("language")]
    public string? Language { get; set; }

    [JsonPropertyName("autoCheckBasisUpdates")]
    public bool AutoCheckBasisUpdates { get; set; } = true;

    [JsonPropertyName("validateAfterInstall")]
    public bool ValidateAfterInstall { get; set; }

    [JsonPropertyName("headlessValidation")]
    public bool HeadlessValidation { get; set; }

    [JsonPropertyName("dismissedBasisUpdates")]
    public List<string> DismissedBasisUpdates { get; set; } = new();

    [JsonPropertyName("newProjectLocation")]
    public string? NewProjectLocation { get; set; }

    [JsonPropertyName("cloneLeaveOut")]
    public List<string> CloneLeaveOut { get; set; } = new();

    [JsonPropertyName("useCloneCache")]
    public bool UseCloneCache { get; set; } = true;

    // Collapsible sections the user opened or closed, keyed by section id (true = open). A section
    // that isn't listed starts the way its view declares it.
    [JsonPropertyName("expandedSections")]
    public Dictionary<string, bool> ExpandedSections { get; set; } = new();

    [JsonPropertyName("windowWidth")]
    public double? WindowWidth { get; set; }

    [JsonPropertyName("windowHeight")]
    public double? WindowHeight { get; set; }

    [JsonPropertyName("windowMaximized")]
    public bool WindowMaximized { get; set; }
}
