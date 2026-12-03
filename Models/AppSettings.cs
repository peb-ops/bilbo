namespace Bilbo.Models;

/// <summary>Persisted to %APPDATA%\Bilbo\settings.json.</summary>
public sealed class AppSettings
{
    public double? Left { get; set; }
    public double? Top { get; set; }
    public double Width { get; set; } = 1280;
    public double Height { get; set; } = 800;
    public bool Maximized { get; set; }
    public double SplitRatio { get; set; } = 0.5;

    public PanelSettings LeftPanel { get; set; } = new();
    public PanelSettings RightPanel { get; set; } = new();
    /// <summary>Folders sorted by something other than name (A to Z), most recent last. See <see cref="Models.FolderSorts"/>.</summary>
    public List<FolderSort> FolderSorts { get; set; } = new();
    /// <summary>Folders opened in either panel, most recent first. See <see cref="Models.RecentFolders"/>.</summary>
    public List<string> RecentFolders { get; set; } = new();
    public int ActivePanel { get; set; }

    public bool ShowHidden { get; set; }
    /// <summary>"System", "Light" or "Dark".</summary>
    public string Theme { get; set; } = "System";
    public bool CompactRows { get; set; }
    public bool ShowPlaces { get; set; } = true;
    /// <summary>The sidebar's folder tree opens down to the active panel's folder as you navigate.</summary>
    public bool FollowFolderTree { get; set; } = true;
    /// <summary>Sidebar: height of the favorites section above the folder tree.</summary>
    public double FavoritesHeight { get; set; } = 220;
    /// <summary>Last choice in the copy/move dialog: Ask, Replace, Skip, KeepBoth.</summary>
    public string ConflictMode { get; set; } = "Ask";
    public bool ConfirmDelete { get; set; } = true;
    public string Editor { get; set; } = "notepad.exe";
    /// <summary>Instant search on all drives via the elevated indexer helper (asks for admin once per session).</summary>
    public bool InstantSearch { get; set; }
    /// <summary>The shortcuts & features guide was shown once (it opens by itself on first launch).</summary>
    public bool GuideShown { get; set; }
    /// <summary>Git pane and commands; off by default so people who don't use git never see them.</summary>
    public bool GitEnabled { get; set; }
    /// <summary>The user's own buttons in the Git pane.</summary>
    public List<GitButton> GitButtons { get; set; } = new();
    /// <summary>Old flat favorites list; migrated into <see cref="FavoriteTree"/> on first start.</summary>
    public List<string> Favorites { get; set; } = new();
    /// <summary>Favorites with folders for organizing them. Null until created.</summary>
    public System.Collections.ObjectModel.ObservableCollection<FavoriteNode>? FavoriteTree { get; set; }
}

/// <summary>A Git pane button: runs <c>git Arguments</c>; "{input}" in the arguments asks for a value first.</summary>
public sealed class GitButton
{
    public string Label { get; set; } = "";
    public string Arguments { get; set; } = "";
}

public sealed class PanelSettings
{
    public List<string> Tabs { get; set; } = new();
    public int ActiveTab { get; set; }
    /// <summary>Indexes (in <see cref="Tabs"/>) of locked tabs.</summary>
    public List<int> LockedTabs { get; set; } = new();
}
