using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using UnityEditor;
using UnityEngine;
using static DependenciesHunter.DependenciesMapUtilities;

namespace DependenciesHunter
{
	/// <summary>
	/// Finds and resolves duplicate assets in the project using DependenciesHunter's dependency map.
	/// Keeps the first file and redirects all references to it, then deletes duplicates.
	/// </summary>
	public class DuplicateAssetsResolverWindow : EditorWindow
	{
		private Vector2 _scrollPosition;
		private List<DuplicateGroup> _results = new();
		private bool _isScanning;
		private List<string> _scanFolders = new() { "Assets" };
		private List<string> _excludePatterns = new();
		private List<string> _priorityFolders = new();
		private Dictionary<string, string[]> _forwardDeps;
		private Dictionary<string, List<string>> _reverseDeps;
		private Dictionary<string, HashSet<string>> _textGuidsCache;
		private HashSet<string> _fixedGroups = new();

		private static readonly HashSet<string> ScanExtensions = new()
		{
			".fbx", ".png", ".jpg", ".jpeg", ".tga", ".tiff",
			".mat", ".anim", ".prefab", ".asset", ".unity",
			".mp3", ".wav", ".ogg"
		};

		[MenuItem("Tools/Dependencies Hunter/Duplicate Assets Resolver")]
		public static void ShowWindow()
		{
			GetWindow<DuplicateAssetsResolverWindow>("Duplicate Resolver");
		}

		private void OnGUI()
		{
			EditorGUILayout.LabelField("🔍 Duplicate Assets Resolver", EditorStyles.boldLabel);
			EditorGUILayout.HelpBox("Uses DependenciesHunter to find duplicates and safely redirect references.", MessageType.Info);
			EditorGUILayout.Space();

			EditorGUILayout.LabelField("Scan Folders:", EditorStyles.boldLabel);
			for (int i = 0; i < _scanFolders.Count; i++)
			{
				EditorGUILayout.BeginHorizontal();
				_scanFolders[i] = EditorGUILayout.TextField(_scanFolders[i]);
				GUI.enabled = _scanFolders.Count > 1;
				if (GUILayout.Button("-", GUILayout.Width(25)))
				{
					_scanFolders.RemoveAt(i);
					i--;
				}
				GUI.enabled = true;
				EditorGUILayout.EndHorizontal();
			}
			if (GUILayout.Button("+ Add Folder", GUILayout.Width(100)))
			{
				_scanFolders.Add("Assets");
			}

			EditorGUILayout.Space();

			EditorGUILayout.LabelField("Exclude Patterns (path or filename contains):", EditorStyles.boldLabel);
			for (int i = 0; i < _excludePatterns.Count; i++)
			{
				EditorGUILayout.BeginHorizontal();
				_excludePatterns[i] = EditorGUILayout.TextField(_excludePatterns[i]);
				if (GUILayout.Button("-", GUILayout.Width(25)))
				{
					_excludePatterns.RemoveAt(i);
					i--;
				}
				EditorGUILayout.EndHorizontal();
			}
			if (GUILayout.Button("+ Add Exclude", GUILayout.Width(100)))
			{
				_excludePatterns.Add("");
			}

			EditorGUILayout.Space();

			EditorGUILayout.LabelField("Priority Folders (highest priority first, for Auto-Resolve):", EditorStyles.boldLabel);
			for (int i = 0; i < _priorityFolders.Count; i++)
			{
				EditorGUILayout.BeginHorizontal();
				EditorGUILayout.LabelField($"{i + 1}.", GUILayout.Width(20));
				_priorityFolders[i] = EditorGUILayout.TextField(_priorityFolders[i]);
				GUI.enabled = i > 0;
				if (GUILayout.Button("↑", GUILayout.Width(25)))
				{
					(_priorityFolders[i - 1], _priorityFolders[i]) = (_priorityFolders[i], _priorityFolders[i - 1]);
				}
				GUI.enabled = true;
				if (GUILayout.Button("-", GUILayout.Width(25)))
				{
					_priorityFolders.RemoveAt(i);
					i--;
				}
				EditorGUILayout.EndHorizontal();
			}
			if (GUILayout.Button("+ Add Priority Folder", GUILayout.Width(140)))
			{
				_priorityFolders.Add("Assets");
			}

			EditorGUILayout.Space();

			GUI.enabled = !_isScanning;
			if (GUILayout.Button("Scan for Duplicates", GUILayout.Height(30)))
			{
				ScanForDuplicates();
			}
			GUI.enabled = true;

			EditorGUILayout.Space();

			if (_isScanning)
			{
				EditorGUILayout.HelpBox("Scanning... Building dependency map, this may take a moment.", MessageType.Info);
			}

			if (_results.Count > 0)
			{
				DisplayResults();
			}
			else if (!_isScanning)
			{
				EditorGUILayout.HelpBox("No duplicates found or scan not yet run.", MessageType.Info);
			}
		}

		private void ScanForDuplicates()
		{
			_isScanning = true;
			_results.Clear();
			_fixedGroups.Clear();

			// Build dependency map using DependenciesHunter
			EditorUtility.DisplayProgressBar("Duplicate Resolver", "Building dependency map...", 0.3f);
			DependenciesMapUtilities.FillReverseDependenciesMap(
				scanAssetReferences: false,
				binarySerialization: false,
				out _reverseDeps,
				out _forwardDeps,
				out _textGuidsCache);

			EditorUtility.DisplayProgressBar("Duplicate Resolver", "Computing file hashes...", 0.6f);

			var activeExcludePatterns = _excludePatterns
				.Where(p => !string.IsNullOrWhiteSpace(p))
				.Select(p => p.Trim())
				.ToList();

			var fileHashes = new Dictionary<string, List<string>>();
			var files = _scanFolders
				.Where(Directory.Exists)
				.SelectMany(folder => Directory.GetFiles(folder, "*.*", SearchOption.AllDirectories))
				.Where(f => ScanExtensions.Contains(Path.GetExtension(f).ToLower()) && !f.EndsWith(".meta"))
				.Where(f => !IsExcluded(f, activeExcludePatterns))
				.Distinct()
				.ToList();

			for (int i = 0; i < files.Count; i++)
			{
				var filePath = files[i];
				EditorUtility.DisplayProgressBar("Duplicate Resolver", filePath, 0.6f + (float)i / files.Count * 0.3f);

				var hash = ComputeFileHash(filePath);
				if (!fileHashes.ContainsKey(hash))
				{
					fileHashes[hash] = new List<string>();
				}
				fileHashes[hash].Add(filePath);
			}

			EditorUtility.ClearProgressBar();

			// Filter to only duplicates
			foreach (var kvp in fileHashes.Where(x => x.Value.Count > 1))
			{
				_results.Add(new DuplicateGroup
				{
					Hash = kvp.Key,
					Files = kvp.Value.OrderBy(f => f).ToList(),
					Size = new FileInfo(kvp.Value[0]).Length
				});
			}

			_results = _results.OrderByDescending(g => g.Size).ToList();
			_isScanning = false;

			if (_results.Count > 0)
			{
				var wastedSpace = _results.Sum(g => g.Size * (g.Files.Count - 1));
				Debug.Log($"Found {_results.Count} duplicate groups with {_results.Sum(g => g.Files.Count)} total duplicated files. " +
						$"Wasted space: {FormatBytes(wastedSpace)}");
			}
		}

		private void DisplayResults()
		{
			var totalWasted = _results.Sum(g => g.Size * (g.Files.Count - 1));
			var remainingGroups = _results.Count(g => !_fixedGroups.Contains(g.Id));
			EditorGUILayout.LabelField($"Found {_results.Count} duplicate groups", EditorStyles.boldLabel);
			EditorGUILayout.LabelField($"Remaining: {remainingGroups} | Wasted space: {FormatBytes(totalWasted)}", EditorStyles.miniLabel);
			EditorGUILayout.Space();

			GUI.enabled = remainingGroups > 0;
			if (GUILayout.Button("🔧 Fix All Remaining Duplicates", GUILayout.Height(30)))
			{
				if (EditorUtility.DisplayDialog("Fix All Duplicates",
					$"This will delete duplicate files and update all references using dependency map.\n\nMake sure to backup first!",
					"Fix All", "Cancel"))
				{
					FixAllDuplicates();
				}
			}
			GUI.enabled = true;

			var priorityFolders = _priorityFolders
				.Where(p => !string.IsNullOrWhiteSpace(p))
				.Select(p => p.Trim())
				.ToList();

			GUI.enabled = remainingGroups > 0 && priorityFolders.Count > 0;
			if (GUILayout.Button("🤖 Auto-Resolve Using Priority Folders", GUILayout.Height(30)))
			{
				if (EditorUtility.DisplayDialog("Auto-Resolve Duplicates",
					"This will automatically resolve groups where exactly one file is inside a priority folder, " +
					"deleting the rest and redirecting references to it.\n\n" +
					"Groups with no match, or with multiple copies inside the same priority folder, are left for manual review.\n\n" +
					"Make sure to backup first!",
					"Auto-Resolve", "Cancel"))
				{
					AutoResolveDuplicates(priorityFolders);
				}
			}
			GUI.enabled = true;

			EditorGUILayout.Space();

			_scrollPosition = EditorGUILayout.BeginScrollView(_scrollPosition);

			foreach (var group in _results)
			{
				var isFixed = _fixedGroups.Contains(group.Id);
				var wastedForGroup = group.Size * (group.Files.Count - 1);

				var groupColor = isFixed ? new Color(0.6f, 0.8f, 0.6f) : Color.white;
				var statusLabel = isFixed ? "✅ FIXED" : "⏳ PENDING";

				EditorGUILayout.BeginHorizontal();
				var prevColor = GUI.color;
				GUI.color = groupColor;
				EditorGUILayout.LabelField($"📋 {FormatBytes(group.Size)} × {group.Files.Count} copies " +
					$"({FormatBytes(wastedForGroup)} wasted) {statusLabel}", EditorStyles.boldLabel);
				GUI.color = prevColor;
				EditorGUILayout.EndHorizontal();

				for (int i = 0; i < group.Files.Count; i++)
				{
					var file = group.Files[i];
					var isKeep = i == group.KeepIndex;
					var label = isKeep ? "✅ KEEP" : "❌ DELETE";

					EditorGUILayout.BeginHorizontal();
					GUI.enabled = !isFixed;
					var newIsKeep = EditorGUILayout.ToggleLeft("Keep", isKeep, GUILayout.Width(60));
					if (newIsKeep && !isKeep)
					{
						group.KeepIndex = i;
					}
					GUI.enabled = true;
					EditorGUILayout.LabelField($"  {label} {file}", EditorStyles.miniLabel);
					if (GUILayout.Button("Ping", GUILayout.Width(50)))
					{
						var asset = AssetDatabase.LoadAssetAtPath<UnityEngine.Object>(file);
						if (asset != null)
							EditorGUIUtility.PingObject(asset);
					}
					EditorGUILayout.EndHorizontal();
				}

				EditorGUILayout.BeginHorizontal();
				GUI.enabled = !isFixed;
				if (GUILayout.Button("Fix This Group", GUILayout.Height(25)))
				{
					if (EditorUtility.DisplayDialog("Fix Duplicate Group",
						$"This will delete {group.Files.Count - 1} file(s) and update all references.\n\nMake sure to backup first!",
						"Fix", "Cancel"))
					{
						FixDuplicateGroup(group);
					}
				}
				GUI.enabled = true;
				EditorGUILayout.EndHorizontal();

				EditorGUILayout.Space();
			}

			EditorGUILayout.EndScrollView();
		}

		private void FixDuplicateGroup(DuplicateGroup group)
		{
			var (deletedCount, replacedRefsCount) = ResolveGroupCore(group, "Fixing Duplicate Group", 0, 1);

			EditorUtility.ClearProgressBar();
			AssetDatabase.Refresh();

			_fixedGroups.Add(group.Id);

			Debug.Log($"\n✨ Fixed duplicate group!\n" +
				$"Deleted: {deletedCount} files\n" +
				$"Updated references: {replacedRefsCount}");
		}

		private void AutoResolveDuplicates(List<string> priorityFolders)
		{
			var remainingGroups = _results.Where(g => !_fixedGroups.Contains(g.Id)).ToList();
			if (remainingGroups.Count == 0)
			{
				EditorUtility.DisplayDialog("No Duplicates", "All duplicate groups have been fixed!", "OK");
				return;
			}

			var groupsToResolve = new List<DuplicateGroup>();
			int skippedCount = 0;

			foreach (var group in remainingGroups)
			{
				if (TryDetermineAutoKeepIndex(group, priorityFolders, out var keepIndex))
				{
					group.KeepIndex = keepIndex;
					groupsToResolve.Add(group);
				}
				else
				{
					skippedCount++;
				}
			}

			int deletedCount = 0;
			int replacedRefsCount = 0;

			for (int i = 0; i < groupsToResolve.Count; i++)
			{
				var group = groupsToResolve[i];
				var (deleted, replaced) = ResolveGroupCore(group, "Auto-Resolving Duplicates", i, groupsToResolve.Count);
				deletedCount += deleted;
				replacedRefsCount += replaced;
				_fixedGroups.Add(group.Id);
			}

			EditorUtility.ClearProgressBar();
			if (groupsToResolve.Count > 0)
			{
				AssetDatabase.Refresh();
			}

			Debug.Log($"\n🤖 Auto-Resolve finished!\n" +
				$"Resolved: {groupsToResolve.Count} groups\n" +
				$"Skipped (no priority match or ambiguous): {skippedCount} groups\n" +
				$"Deleted: {deletedCount} files\n" +
				$"Updated references: {replacedRefsCount}");

			EditorUtility.DisplayDialog("Auto-Resolve Complete",
				$"Resolved: {groupsToResolve.Count} groups\nSkipped: {skippedCount} groups (left for manual review)",
				"OK");
		}

		/// <summary>
		/// Picks the single file inside the highest-priority folder that has a match.
		/// Skips (returns false) when a priority folder contains more than one copy (ambiguous)
		/// or when no file falls under any configured priority folder.
		/// </summary>
		private bool TryDetermineAutoKeepIndex(DuplicateGroup group, List<string> priorityFolders, out int keepIndex)
		{
			keepIndex = -1;

			foreach (var folder in priorityFolders)
			{
				var normalizedFolder = folder.Replace('\\', '/').TrimEnd('/') + "/";
				var matches = new List<int>();

				for (int i = 0; i < group.Files.Count; i++)
				{
					var normalizedFile = group.Files[i].Replace('\\', '/');
					if (normalizedFile.StartsWith(normalizedFolder, StringComparison.OrdinalIgnoreCase))
					{
						matches.Add(i);
					}
				}

				if (matches.Count == 1)
				{
					keepIndex = matches[0];
					return true;
				}

				if (matches.Count > 1)
				{
					// Duplicate exists within the priority folder itself - ambiguous, needs manual review.
					return false;
				}
			}

			return false;
		}

		private void FixAllDuplicates()
		{
			var remainingGroups = _results.Where(g => !_fixedGroups.Contains(g.Id)).ToList();
			if (remainingGroups.Count == 0)
			{
				EditorUtility.DisplayDialog("No Duplicates", "All duplicate groups have been fixed!", "OK");
				return;
			}

			int deletedCount = 0;
			int replacedRefsCount = 0;

			for (int i = 0; i < remainingGroups.Count; i++)
			{
				var group = remainingGroups[i];
				var (deleted, replaced) = ResolveGroupCore(group, "Fixing All Duplicates", i, remainingGroups.Count);
				deletedCount += deleted;
				replacedRefsCount += replaced;
				_fixedGroups.Add(group.Id);
			}

			EditorUtility.ClearProgressBar();
			AssetDatabase.Refresh();
			Debug.Log($"\n✨ Fixed all remaining duplicates!\n" +
				$"Deleted: {deletedCount} files\n" +
				$"Updated references: {replacedRefsCount}");
		}

		/// <summary>
		/// Deletes every file in the group except group.KeepIndex and redirects references to the kept file,
		/// showing a Unity progress bar for the current group (groupIndex/groupCount) and the file within it.
		/// </summary>
		private (int deletedCount, int replacedRefsCount) ResolveGroupCore(DuplicateGroup group, string progressTitle, int groupIndex, int groupCount)
		{
			int deletedCount = 0;
			int replacedRefsCount = 0;
			int totalDuplicatesToDelete = group.Files.Count - 1;
			int processedCount = 0;

			var keepFile = group.Files[group.KeepIndex];
			var keepGuid = ExtractGuidFromMeta(keepFile + ".meta");

			if (string.IsNullOrEmpty(keepGuid))
			{
				Debug.LogWarning($"Could not extract GUID from {keepFile}.meta, skipping group");
				return (0, 0);
			}

			for (int i = 0; i < group.Files.Count; i++)
			{
				if (i == group.KeepIndex)
					continue;

				var deleteFile = group.Files[i];
				var deleteGuid = ExtractGuidFromMeta(deleteFile + ".meta");

				var overallProgress = (groupIndex + (float)processedCount / totalDuplicatesToDelete) / groupCount;
				var cancelled = EditorUtility.DisplayCancelableProgressBar(progressTitle,
					$"Group {groupIndex + 1}/{groupCount} — {Path.GetFileName(deleteFile)}\nDeleted so far: {deletedCount} | Refs updated: {replacedRefsCount}",
					overallProgress);

				if (cancelled)
				{
					Debug.LogWarning("Resolve cancelled by user.");
					break;
				}

				if (string.IsNullOrEmpty(deleteGuid))
				{
					Debug.LogWarning($"Could not extract GUID from {deleteFile}.meta, skipping");
					processedCount++;
					continue;
				}

				// Replace all references using dependency map
				replacedRefsCount += ReplaceGuidUsingDependencyMap(deleteGuid, keepGuid, deleteFile);

				// Delete the duplicate
				if (File.Exists(deleteFile))
				{
					File.Delete(deleteFile);
					Debug.Log($"✅ Deleted duplicate: {deleteFile}");
				}

				if (File.Exists(deleteFile + ".meta"))
				{
					File.Delete(deleteFile + ".meta");
				}

				deletedCount++;
				processedCount++;
			}

			return (deletedCount, replacedRefsCount);
		}

		private int ReplaceGuidUsingDependencyMap(string oldGuid, string newGuid, string deleteFilePath = null)
		{
			if (_reverseDeps == null || _forwardDeps == null)
			{
				Debug.LogWarning("Dependency map not loaded, falling back to file search");
				return ReplaceGuidInFiles(oldGuid, newGuid);
			}

			int count = 0;
			var filesToUpdate = new HashSet<string>();

			// Find files that reference the deleted asset using reverse dependency map
			if (!string.IsNullOrEmpty(deleteFilePath) && _reverseDeps.TryGetValue(deleteFilePath, out var referencingFiles))
			{
				// Direct approach: use reverse deps to find files that reference the deleted asset
				foreach (var referencingFile in referencingFiles)
				{
					filesToUpdate.Add(referencingFile);
				}
			}
			else
			{
				// Fallback: scan files that might have direct GUID references
				// Check only files that have forward dependencies (likely to contain GUID references)
				foreach (var kvp in _forwardDeps)
				{
					var filePath = kvp.Key;
					if (kvp.Value.Length > 0)
					{
						filesToUpdate.Add(filePath);
					}
				}
			}

			// Update found files with new GUID
			foreach (var filePath in filesToUpdate)
			{
				if (!File.Exists(filePath))
					continue;

				try
				{
					var content = File.ReadAllText(filePath);
					if (content.Contains(oldGuid))
					{
						var newContent = content.Replace(oldGuid, newGuid);
						File.WriteAllText(filePath, newContent);
						count++;
						Debug.Log($"Updated references in: {filePath}");
					}
				}
				catch (System.Exception ex)
				{
					Debug.LogWarning($"Could not update {filePath}: {ex.Message}");
				}
			}

			return count;
		}

		private int ReplaceGuidInFiles(string oldGuid, string newGuid)
		{
			int count = 0;
			var filesToUpdate = Directory.GetFiles("Assets", "*.*", SearchOption.AllDirectories)
				.Where(f => f.EndsWith(".prefab") || f.EndsWith(".unity") || f.EndsWith(".asset") ||
						   f.EndsWith(".mat") || f.EndsWith(".anim") || f.EndsWith(".yaml"))
				.ToList();

			foreach (var filePath in filesToUpdate)
			{
				try
				{
					var content = File.ReadAllText(filePath);
					if (content.Contains(oldGuid))
					{
						var newContent = content.Replace(oldGuid, newGuid);
						File.WriteAllText(filePath, newContent);
						count++;
						Debug.Log($"Updated references in: {filePath}");
					}
				}
				catch (System.Exception ex)
				{
					Debug.LogWarning($"Could not update {filePath}: {ex.Message}");
				}
			}

			return count;
		}

		private string ExtractGuidFromMeta(string metaFilePath)
		{
			if (!File.Exists(metaFilePath))
				return null;

			try
			{
				var lines = File.ReadAllLines(metaFilePath);
				foreach (var line in lines)
				{
					if (line.Contains("guid:"))
					{
						var parts = line.Split(':');
						if (parts.Length >= 2)
						{
							return parts[1].Trim();
						}
					}
				}
			}
			catch (System.Exception ex)
			{
				Debug.LogError($"Error reading {metaFilePath}: {ex.Message}");
			}

			return null;
		}

		private bool IsExcluded(string filePath, List<string> excludePatterns)
		{
			if (excludePatterns.Count == 0)
				return false;

			var normalizedPath = filePath.Replace('\\', '/');
			var fileName = Path.GetFileName(filePath);

			return excludePatterns.Any(pattern =>
				normalizedPath.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0 ||
				fileName.IndexOf(pattern, StringComparison.OrdinalIgnoreCase) >= 0);
		}

		private string ComputeFileHash(string filePath)
		{
			using (var md5 = MD5.Create())
			{
				using (var stream = File.OpenRead(filePath))
				{
					var hash = md5.ComputeHash(stream);
					return System.BitConverter.ToString(hash).Replace("-", "").ToLower();
				}
			}
		}

		private string FormatBytes(long bytes)
		{
			string[] sizes = { "B", "KB", "MB", "GB" };
			double len = bytes;
			int order = 0;
			while (len >= 1024 && order < sizes.Length - 1)
			{
				order++;
				len = len / 1024;
			}
			return $"{len:0.##} {sizes[order]}";
		}

		private class DuplicateGroup
		{
			public string Hash;
			public List<string> Files;
			public long Size;
			public int KeepIndex;
			public string Id => Hash; // Use hash as unique identifier
		}
	}
}
