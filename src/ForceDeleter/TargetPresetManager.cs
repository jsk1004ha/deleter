using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ForceDeleter;

public sealed class TargetPreset
{
    public string Name { get; set; } = string.Empty;
    public List<string> Paths { get; set; } = [];
}

public sealed record PresetLoadResult(
    IReadOnlyList<string> ResolvedPaths,
    IReadOnlyList<string> MissingEntries,
    IReadOnlyList<TargetPreset> Presets);

/// <summary>
/// JSON 프리셋(삭제 대상 목록) 파싱, 경로 확장(환경 변수·상대 경로·와일드카드) 및 저장/내보내기를 담당합니다.
/// 지원 형식:
/// 1) 문자열 배열: ["C:\\temp\\a.txt", "%TEMP%\\cache"]
/// 2) 단일 프리셋 객체: { "name": "Temp Cleanup", "paths": [...] } ("targets"/"files" 별칭 지원)
/// 3) 다중 프리셋 컬렉션: { "presets": [ { "name": "...", "paths": [...] }, ... ] }
/// </summary>
public static class TargetPresetManager
{
    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true
    };

    public static IReadOnlyList<TargetPreset> ParseJson(string json, string fallbackName = "Imported Preset")
    {
        if (string.IsNullOrWhiteSpace(json))
            return [];

        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions
        {
            CommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true
        });

        JsonElement root = doc.RootElement;
        var presets = new List<TargetPreset>();

        if (root.ValueKind == JsonValueKind.Array)
        {
            // 배열 요소가 문자열이면 단일 프리셋, 객체면 프리셋 배열로 해석
            bool hasObjects = false;
            bool hasStrings = false;
            foreach (JsonElement item in root.EnumerateArray())
            {
                if (item.ValueKind == JsonValueKind.Object) hasObjects = true;
                else if (item.ValueKind == JsonValueKind.String) hasStrings = true;
            }

            if (hasObjects && !hasStrings)
            {
                int idx = 1;
                foreach (JsonElement item in root.EnumerateArray())
                {
                    if (TryReadPresetObject(item, $"{fallbackName} #{idx}", out TargetPreset? parsed) && parsed != null)
                    {
                        presets.Add(parsed);
                        idx++;
                    }
                }
            }
            else
            {
                List<string> paths = ReadStringArray(root);
                if (paths.Count > 0)
                {
                    presets.Add(new TargetPreset { Name = fallbackName, Paths = paths });
                }
            }

            return presets;
        }

        if (root.ValueKind == JsonValueKind.Object)
        {
            if (TryGetPropertyIgnoreCase(root, "presets", out JsonElement presetsElem) &&
                presetsElem.ValueKind == JsonValueKind.Array)
            {
                int idx = 1;
                foreach (JsonElement item in presetsElem.EnumerateArray())
                {
                    if (TryReadPresetObject(item, $"Preset #{idx}", out TargetPreset? parsed) && parsed != null)
                    {
                        presets.Add(parsed);
                        idx++;
                    }
                }
                return presets;
            }

            if (TryReadPresetObject(root, fallbackName, out TargetPreset? single) && single != null)
            {
                presets.Add(single);
            }
        }

        return presets;
    }

    public static IReadOnlyList<TargetPreset> LoadPresetsFromFile(string jsonFilePath)
    {
        string text = File.ReadAllText(jsonFilePath, Encoding.UTF8);
        string fallbackName = Path.GetFileNameWithoutExtension(jsonFilePath);
        if (string.IsNullOrWhiteSpace(fallbackName))
            fallbackName = "Imported Preset";
        return ParseJson(text, fallbackName);
    }

    public static PresetLoadResult ResolvePresetPaths(
        IEnumerable<TargetPreset> presets,
        string? baseDirectory = null)
    {
        var presetList = presets.ToList();
        var resolved = new List<string>();
        var missing = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (TargetPreset preset in presetList)
        {
            foreach (string rawEntry in preset.Paths)
            {
                if (!string.IsNullOrWhiteSpace(rawEntry))
                {
                    string expanded = ExpandEntryPath(rawEntry, baseDirectory, expandEnvVars: true);
                    if (string.IsNullOrWhiteSpace(expanded))
                        continue;

                    if (ContainsWildcardInLeaf(expanded, out string parentDir, out string pattern))
                    {
                        bool matchedAny = TryEnumerateWildcardMatches(parentDir, pattern, seen, resolved);
                        if (!matchedAny && rawEntry.Contains('%'))
                        {
                            string literalExpanded = ExpandEntryPath(rawEntry, baseDirectory, expandEnvVars: false);
                            if (!string.Equals(literalExpanded, expanded, StringComparison.Ordinal) &&
                                ContainsWildcardInLeaf(literalExpanded, out string litParent, out string litPattern))
                            {
                                matchedAny = TryEnumerateWildcardMatches(litParent, litPattern, seen, resolved);
                            }
                        }

                        if (!matchedAny)
                            missing.Add(rawEntry);
                        continue;
                    }

                    if (TryResolveExistingCandidate(expanded, out string candidate))
                    {
                        if (seen.Add(candidate))
                            resolved.Add(candidate);
                        continue;
                    }

                    // Fallback: preserve literal filenames containing '%ENV%' substrings (e.g. "report_%OS%_100%.txt")
                    if (rawEntry.Contains('%'))
                    {
                        string literalPath = ExpandEntryPath(rawEntry, baseDirectory, expandEnvVars: false);
                        if (!string.Equals(literalPath, expanded, StringComparison.Ordinal) &&
                            TryResolveExistingCandidate(literalPath, out string literalCandidate))
                        {
                            if (seen.Add(literalCandidate))
                                resolved.Add(literalCandidate);
                            continue;
                        }
                    }

                    missing.Add(rawEntry);
                }
            }
        }

        return new PresetLoadResult(resolved, missing, presetList);
    }

    public static PresetLoadResult LoadAndResolveFile(string jsonFilePath)
    {
        IReadOnlyList<TargetPreset> presets = LoadPresetsFromFile(jsonFilePath);
        string? baseDir = Path.GetDirectoryName(Path.GetFullPath(jsonFilePath));
        return ResolvePresetPaths(presets, baseDir);
    }

    public static void ExportPresetFile(string jsonFilePath, string name, IEnumerable<string> paths)
    {
        var preset = new TargetPreset
        {
            Name = string.IsNullOrWhiteSpace(name) ? Path.GetFileNameWithoutExtension(jsonFilePath) : name.Trim(),
            Paths = paths.Where(p => !string.IsNullOrWhiteSpace(p)).Distinct(StringComparer.OrdinalIgnoreCase).ToList()
        };

        string? dir = Path.GetDirectoryName(jsonFilePath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string json = JsonSerializer.Serialize(preset, WriteOptions);
        File.WriteAllText(jsonFilePath, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
    }

    public static List<TargetPreset> LoadSavedPresets(string dataDirectory)
    {
        string path = Path.Combine(dataDirectory, "presets.json");
        if (!File.Exists(path))
            return [];

        try
        {
            string json = File.ReadAllText(path, Encoding.UTF8);
            return ParseJson(json, "Saved Preset").ToList();
        }
        catch
        {
            return [];
        }
    }

    public static void SavePresets(string dataDirectory, IEnumerable<TargetPreset> presets)
    {
        Directory.CreateDirectory(dataDirectory);
        string path = Path.Combine(dataDirectory, "presets.json");
        string temporary = path + ".tmp";
        var payload = new
        {
            presets = presets
                .Where(p => !string.IsNullOrWhiteSpace(p.Name))
                .Select(p => new TargetPreset
                {
                    Name = p.Name.Trim(),
                    Paths = p.Paths.Where(x => !string.IsNullOrWhiteSpace(x)).ToList()
                })
                .ToList()
        };
        File.WriteAllText(temporary, JsonSerializer.Serialize(payload, WriteOptions), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
        File.Move(temporary, path, overwrite: true);
    }

    private static bool TryEnumerateWildcardMatches(
        string parentDir,
        string pattern,
        HashSet<string> seen,
        List<string> resolved)
    {
        bool matchedAny = false;
        string longParent = SecurityManager.ToLongPath(parentDir);
        if (NativeMethods.GetFileAttributesW(longParent) == NativeMethods.INVALID_FILE_ATTRIBUTES &&
            !Directory.Exists(parentDir))
        {
            return false;
        }

        try
        {
            foreach (string match in Directory.EnumerateFileSystemEntries(parentDir, pattern))
            {
                string normalizedMatch = SecurityManager.ResolveTargetPath(match);
                if (seen.Add(normalizedMatch))
                    resolved.Add(normalizedMatch);
                matchedAny = true;
            }
        }
        catch
        {
            // 권한/경로 오류 시 미매칭으로 기록
        }

        return matchedAny;
    }

    private static bool TryResolveExistingCandidate(string path, out string candidate)
    {
        candidate = string.Empty;
        try
        {
            candidate = SecurityManager.ResolveTargetPath(path);
        }
        catch
        {
            return false;
        }

        return NativeMethods.GetFileAttributesW(SecurityManager.ToLongPath(candidate)) != NativeMethods.INVALID_FILE_ATTRIBUTES
            || File.Exists(candidate)
            || Directory.Exists(candidate);
    }

    internal static string ExpandEntryPath(string rawEntry, string? baseDirectory, bool expandEnvVars = true)
    {
        // Always strip surrounding quotes and leading whitespace; only strip trailing whitespace when not literal-significant.
        string trimmed = rawEntry.TrimStart().Trim('"');
        if (trimmed.Length > 0 && char.IsWhiteSpace(trimmed[0]))
            trimmed = trimmed.TrimStart();
        if (!SecurityManager.NeedsLiteralExtendedPrefix(trimmed))
            trimmed = trimmed.TrimEnd();

        string expanded = expandEnvVars ? Environment.ExpandEnvironmentVariables(trimmed) : trimmed;
        if (string.IsNullOrWhiteSpace(expanded))
            return string.Empty;

        if (!Path.IsPathRooted(expanded) && !string.IsNullOrWhiteSpace(baseDirectory))
        {
            return Path.Combine(baseDirectory, expanded);
        }

        return expanded;
    }

    private static bool ContainsWildcardInLeaf(string path, out string parentDir, out string pattern)
    {
        parentDir = string.Empty;
        pattern = string.Empty;

        int lastSep = path.LastIndexOfAny(['\\', '/']);
        string leaf = lastSep >= 0 ? path[(lastSep + 1)..] : path;
        if (leaf.IndexOfAny(['*', '?']) < 0)
            return false;

        parentDir = lastSep > 0 ? path[..lastSep] : (lastSep == 0 ? path[..1] : Environment.CurrentDirectory);
        if (parentDir.Length == 2 && parentDir[1] == ':')
            parentDir += "\\";
        pattern = leaf;
        return true;
    }

    private static bool TryReadPresetObject(JsonElement obj, string fallbackName, out TargetPreset? preset)
    {
        preset = null;
        if (obj.ValueKind != JsonValueKind.Object)
            return false;

        string name = fallbackName;
        if (TryGetPropertyIgnoreCase(obj, "name", out JsonElement nameElem) &&
            nameElem.ValueKind == JsonValueKind.String &&
            !string.IsNullOrWhiteSpace(nameElem.GetString()))
        {
            name = nameElem.GetString()!.Trim();
        }

        JsonElement pathsElem = default;
        bool foundPaths =
            TryGetPropertyIgnoreCase(obj, "paths", out pathsElem) ||
            TryGetPropertyIgnoreCase(obj, "targets", out pathsElem) ||
            TryGetPropertyIgnoreCase(obj, "files", out pathsElem);

        if (!foundPaths || pathsElem.ValueKind != JsonValueKind.Array)
            return false;

        List<string> paths = ReadStringArray(pathsElem);
        preset = new TargetPreset { Name = name, Paths = paths };
        return true;
    }

    private static List<string> ReadStringArray(JsonElement array)
    {
        var result = new List<string>();
        foreach (JsonElement elem in array.EnumerateArray())
        {
            if (elem.ValueKind == JsonValueKind.String)
            {
                string? value = elem.GetString();
                if (!string.IsNullOrWhiteSpace(value))
                    result.Add(value);
            }
        }
        return result;
    }

    private static bool TryGetPropertyIgnoreCase(JsonElement obj, string propertyName, out JsonElement value)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (prop.Name.Equals(propertyName, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }
        value = default;
        return false;
    }
}
