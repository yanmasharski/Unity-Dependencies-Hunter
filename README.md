
# Unity Dependencies Hunter

A Unity Editor tool for finding unreferenced assets and inspecting asset references across your project.

---

## Installation

Install via git URL by adding this entry in your **manifest.json**:

```json
"com.alexeyperov.unity-dependencies-hunter": "https://github.com/yanmasharski/Unity-Dependencies-Hunter.git#upm"
```

---

## Features

### Unreferenced Assets Window

Open via **Tools → Dependencies Hunter**.

- Lists all assets with zero references in the project
- Optionally lists **all** assets with their reference counts (uncheck *Find Unreferenced Assets Only*)
- Filtering by **path substring** and **asset type**
- Sorting by **type**, **path**, or **file size** (ascending/descending)
- **Delete** currently filtered unreferenced assets in one click
- **Save to Clipboard** — exports the filtered list as text
- Sprites referenced only by their SpriteAtlas are flagged as *implicitly unused*
- Build scenes and project icons are automatically excluded from results

### Find References for Selected Assets

Right-click any asset in the Project window:

| Menu item | Behaviour |
|---|---|
| **[DH] Find References In Project** | Full scan, builds a fresh map |
| **[DH] Find References In Project (Previous Cache)** | Uses the persisted cache — instant results, no scan |

### Addressables support

Define `HUNT_ADDRESSABLES` at the top of `DependenciesHunter.cs` to also detect assets referenced via Addressables `AssetReference` properties. Addressable assets are labelled in results and excluded from the delete action.

---

## Performance

### Incremental Refresh

After the initial full scan the **Refresh** button becomes available. Refresh only rescans assets that were **added**, **modified**, or **deleted** since the last scan — unchanged assets are skipped. This makes subsequent runs significantly faster on large projects.

### Parallel AssetReference Scanning

When text serialization is active and AssetReference scanning is enabled the map is built in three phases:

1. **Main thread** — `AssetDatabase.GetDependencies` for all assets
2. **Parallel** — file I/O and regex extraction of `m_AssetGUID` values (no Unity API, fully thread-safe)
3. **Main thread** — GUID → path resolution and reverse-map construction

### Persistent Cache

The dependency map is saved to `Library/DependenciesHunterCache.json` after every full scan or refresh. On the next Unity session or domain reload the cache is restored automatically — the **Refresh** button is immediately available and **[DH] Find References (Previous Cache)** works without rescanning.

If the cache file is missing and **Previous Cache** is selected, an error is logged and no scan is performed.

---

## Ignore Patterns

By default the following paths/extensions are excluded from results:

```
/Resources/   /Editor/   /Editor Default Resources/   /ThirdParty/
ProjectSettings/   Packages/
*.asmdef   link.xml   *.csv   *.md   *.json   *.xml   *.txt   *.cginc   *.spriteatlas
```

### Custom patterns (ScriptableObject)

In **Analysis Settings → Search Patterns Settings**, click **Create Settings File for Custom RegExp Patterns**. This creates `Assets/Editor/DependenciesHunterIgnorePatterns.asset` — a ScriptableObject you can edit in the Inspector and commit to version control so your whole team shares the same ignore list.

Click **Delete Settings File and Reset to Defaults** to revert to built-in patterns.
