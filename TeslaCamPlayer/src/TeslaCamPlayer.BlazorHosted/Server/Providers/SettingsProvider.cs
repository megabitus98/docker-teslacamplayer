using Microsoft.Extensions.Configuration;
using Serilog;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using TeslaCamPlayer.BlazorHosted.Server.Helpers;
using TeslaCamPlayer.BlazorHosted.Server.Models;
using TeslaCamPlayer.BlazorHosted.Server.Providers.Interfaces;
using TeslaCamPlayer.BlazorHosted.Shared.Models;

namespace TeslaCamPlayer.BlazorHosted.Server.Providers;

public class SettingsProvider : ISettingsProvider
{
    private const string SettingsFileName = "teslacamplayer.settings.json";
    // Stand-in for a secret's real value in API responses and the "unchanged" sentinel on save.
    private const string SecretMask = "••••••••";
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly AppSettingDefinition[] Definitions = CreateDefinitions();

    private readonly object _gate = new();
    private readonly string _settingsFilePath;
    private readonly HashSet<string> _reportedEnvironmentValues = new();
    private bool _isFileUnreadable;
    private string? _replacedToken; // the stored one, until the new one from the environment has worked
    private string? _replacedTokenHash;
    private Settings _settings;
    private PersistedSettings _persistedSettings;

    public SettingsProvider(string? settingsFilePath = null)
    {
        _settingsFilePath = settingsFilePath ?? GetSettingsFilePath();
        _persistedSettings = LoadPersistedSettings();
        ApplyNewConfiguredToken();
        _settings = BuildSettings(true, _persistedSettings.Values);
    }

    // The stored refresh token descends from the one in the environment or appsettings.json, which was used up
    // long ago. A new one there means that the user has logged in again: start over with it.
    private void ApplyNewConfiguredToken()
    {
        var configuredToken = BuildSettings(false, null).TeslaRefreshToken;
        if (string.IsNullOrWhiteSpace(configuredToken))
        {
            return;
        }

        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(configuredToken.Trim())));
        var knownHash = _persistedSettings.ConfiguredTokenHash;
        _persistedSettings.ConfiguredTokenHash = hash;
        if (string.IsNullOrEmpty(knownHash))
        {
            if (_persistedSettings.Values.ContainsKey(nameof(Settings.TeslaRefreshToken)))
            {
                RememberConfiguredToken();
            }
        }
        else if (knownHash != hash && _persistedSettings.Values.Remove(nameof(Settings.TeslaRefreshToken), out _replacedToken))
        {
            _replacedTokenHash = knownHash;
            Log.Information("The Tesla refresh token in the environment or appsettings.json is a new one and is used instead of the stored one.");
        }
    }

    // At once, for the file of an older version: with a token that Tesla no longer accepts nothing else is ever saved.
    private void RememberConfiguredToken()
    {
        try
        {
            SavePersistedSettings(_persistedSettings);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log.Warning(ex, "Failed to save the settings to {Path}", _settingsFilePath);
        }
    }

    public Settings Settings
    {
        get
        {
            lock (_gate)
            {
                var settings = _settings.Clone();
                settings.ReplacedTeslaRefreshToken = _replacedToken;
                return settings;
            }
        }
    }

    public AppSettingsResponse GetAppSettings()
    {
        lock (_gate)
        {
            var persisted = Clone(_persistedSettings);
            return BuildResponse(_settings.Clone(), BuildSettings(false, null), persisted);
        }
    }

    public SaveAppSettingsResponse SaveAppSettings(SaveAppSettingsRequest request)
    {
        lock (_gate)
        {
            request ??= new SaveAppSettingsRequest();

            var errors = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var before = _settings.Clone();
            var persisted = Clone(_persistedSettings);
            var baseline = BuildSettings(false, null);
            var candidateOverrides = new Dictionary<string, string?>(persisted.Values, StringComparer.OrdinalIgnoreCase);
            var resetKeys = new HashSet<string>(request.ResetKeys ?? Array.Empty<string>(), StringComparer.OrdinalIgnoreCase);

            foreach (var key in resetKeys)
            {
                candidateOverrides.Remove(key);
            }

            foreach (var (key, sentValue) in request.Values ?? new Dictionary<string, string?>())
            {
                var rawValue = sentValue;
                if (resetKeys.Contains(key))
                {
                    continue;
                }

                var definition = FindDefinition(key);
                if (definition == null)
                {
                    continue;
                }

                // The client echoes the mask back for an untouched secret — leave the stored value alone. A token
                // pasted into the field lands next to the dots, which are not part of it.
                if (definition.IsSecret && rawValue?.Contains(SecretMask[0]) == true)
                {
                    rawValue = rawValue.Replace(SecretMask[..1], string.Empty);
                    if (string.IsNullOrWhiteSpace(rawValue))
                    {
                        continue;
                    }
                }

                var parsed = definition.Parse(rawValue);
                if (!parsed.Success)
                {
                    errors[key] = parsed.Error ?? "Invalid value.";
                    continue;
                }

                var normalized = parsed.Value ?? string.Empty;
                var baselineValue = definition.GetValue(baseline);

                if (persisted.Values.ContainsKey(key) || !StringEquals(normalized, baselineValue))
                {
                    candidateOverrides[key] = normalized;
                }
                else
                {
                    candidateOverrides.Remove(key);
                }
            }

            var candidateBatchSize = GetCandidateInt(candidateOverrides, baseline, nameof(Settings.IndexingBatchSize));
            var candidateMinBatchSize = GetCandidateInt(candidateOverrides, baseline, nameof(Settings.IndexingMinBatchSize));
            if (candidateMinBatchSize > candidateBatchSize)
            {
                errors[nameof(Settings.IndexingMinBatchSize)] = "Minimum batch size cannot exceed batch size.";
            }

            var candidate = BuildSettings(true, candidateOverrides);
            ValidateSettings(candidate, createDirectories: true, errors);

            if (errors.Count > 0)
            {
                return new SaveAppSettingsResponse
                {
                    Success = false,
                    Message = "Some settings need attention.",
                    Errors = errors,
                    Settings = BuildResponse(_settings.Clone(), baseline, persisted, errors)
                };
            }

            var nextPersisted = new PersistedSettings
            {
                IsConfigured = true,
                ConfiguredTokenHash = persisted.ConfiguredTokenHash,
                Values = candidateOverrides
                    .Where(kvp => !string.IsNullOrWhiteSpace(kvp.Value))
                    .ToDictionary(kvp => kvp.Key, kvp => kvp.Value, StringComparer.OrdinalIgnoreCase)
            };

            try
            {
                SavePersistedSettings(nextPersisted);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log.Error(ex, "Failed to save the settings to {Path}", _settingsFilePath);
                return new SaveAppSettingsResponse
                {
                    Success = false,
                    Message = $"The settings could not be saved to {_settingsFilePath}: {ex.Message}",
                    Settings = BuildResponse(_settings.Clone(), baseline, persisted)
                };
            }

            _persistedSettings = nextPersisted;
            _settings = candidate;

            var requiresClipRefresh = Definitions
                .Where(d => d.CausesClipRefresh)
                .Any(d => !StringEquals(d.GetValue(before), d.GetValue(candidate)));

            return new SaveAppSettingsResponse
            {
                Success = true,
                Message = "Settings saved.",
                RequiresClipRefresh = requiresClipRefresh,
                Settings = BuildResponse(_settings.Clone(), BuildSettings(false, null), Clone(_persistedSettings))
            };
        }
    }

    public void SetPersistedValue(string key, string? value)
    {
        lock (_gate)
        {
            var next = Clone(_persistedSettings);
            next.IsConfigured = true;
            if (string.IsNullOrWhiteSpace(value))
            {
                next.Values.Remove(key);
            }
            else
            {
                next.Values[key] = value;
            }

            SavePersistedSettings(next);
            _persistedSettings = next;
            _settings = BuildSettings(true, next.Values);
        }
    }

    public void CheckThatItCanBeSaved()
    {
        lock (_gate)
        {
            WriteSettingsFile(File.Exists(_settingsFilePath)
                ? File.ReadAllBytes(_settingsFilePath)
                : JsonSerializer.SerializeToUtf8Bytes(_persistedSettings, JsonOptions));
        }
    }

    private AppSettingsResponse BuildResponse(
        Settings effectiveSettings,
        Settings baselineSettings,
        PersistedSettings persisted,
        Dictionary<string, string>? saveErrors = null)
    {
        var configuredJsonKeys = GetConfiguredJsonKeys();
        var items = Definitions
            .Select(definition => BuildItem(definition, effectiveSettings, baselineSettings, persisted, configuredJsonKeys, saveErrors))
            .ToArray();

        var clipsRoot = items.First(i => i.Key == nameof(Settings.ClipsRootPath));
        var needsSetup = !persisted.IsConfigured || !clipsRoot.IsValid;

        return new AppSettingsResponse
        {
            NeedsSetup = needsSetup,
            SetupReason = needsSetup
                ? !clipsRoot.IsValid
                    ? clipsRoot.ValidationMessage
                    : "Review and save the application settings once before using TeslaCamPlayer."
                : null,
            Settings = items
        };
    }

    private static AppSettingItem BuildItem(
        AppSettingDefinition definition,
        Settings effectiveSettings,
        Settings baselineSettings,
        PersistedSettings persisted,
        HashSet<string> configuredJsonKeys,
        Dictionary<string, string>? saveErrors)
    {
        persisted.Values.TryGetValue(definition.Key, out var savedValue);
        var envValue = GetEnvironmentValue(definition);
        var validationMessage = saveErrors != null && saveErrors.TryGetValue(definition.Key, out var saveError)
            ? saveError
            : ValidateSetting(definition.Key, effectiveSettings, createDirectories: false);

        var effectiveValue = definition.GetValue(effectiveSettings);

        if (definition.IsSecret)
        {
            // Never ship a secret's real value to the client. A mask stands in when a value is set.
            return new AppSettingItem
            {
                Key = definition.Key,
                Label = definition.Label,
                Description = definition.Description,
                InputType = definition.InputType,
                Options = definition.Options,
                EnvVarName = definition.EnvVarNames.FirstOrDefault(),
                EnvValue = string.IsNullOrEmpty(envValue) ? null : SecretMask,
                SavedValue = string.IsNullOrEmpty(savedValue) ? null : SecretMask,
                BaselineValue = string.Empty,
                EffectiveValue = string.IsNullOrEmpty(effectiveValue) ? string.Empty : SecretMask,
                Source = savedValue != null ? "WebUI override" : GetBaselineSource(definition, configuredJsonKeys),
                IsRequired = definition.IsRequired,
                IsSecret = true,
                IsValid = string.IsNullOrWhiteSpace(validationMessage),
                ValidationMessage = validationMessage
            };
        }

        return new AppSettingItem
        {
            Key = definition.Key,
            Label = definition.Label,
            Description = definition.Description,
            InputType = definition.InputType,
            Options = definition.Options,
            EnvVarName = definition.EnvVarNames.FirstOrDefault(),
            EnvValue = envValue,
            SavedValue = savedValue,
            BaselineValue = definition.GetValue(baselineSettings),
            EffectiveValue = effectiveValue,
            Source = savedValue != null ? "WebUI override" : GetBaselineSource(definition, configuredJsonKeys),
            IsRequired = definition.IsRequired,
            IsValid = string.IsNullOrWhiteSpace(validationMessage),
            ValidationMessage = validationMessage
        };
    }

    private Settings BuildSettings(bool includeOverrides, Dictionary<string, string?>? overrides)
    {
        var settings = LoadJsonSettings();

        foreach (var definition in Definitions)
        {
            var raw = GetEnvironmentValue(definition);
            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var parsed = definition.Parse(raw);
            if (parsed.Success)
            {
                definition.ApplyValue(settings, parsed.Value ?? string.Empty);
            }
            else if (_reportedEnvironmentValues.Add(definition.Key))
            {
                Log.Warning("The value of {Variable} is ignored. {Error}", definition.EnvVarNames[0], parsed.Error);
            }
        }

        if (includeOverrides && overrides != null)
        {
            foreach (var definition in Definitions)
            {
                if (!overrides.TryGetValue(definition.Key, out var raw) || string.IsNullOrWhiteSpace(raw))
                {
                    continue;
                }

                var parsed = definition.Parse(raw);
                if (parsed.Success)
                {
                    definition.ApplyValue(settings, parsed.Value ?? string.Empty);
                }
            }
        }

        // Last, because the defaults of some paths follow from others.
        NormalizeSettings(settings);
        return settings;
    }

    private static Settings LoadJsonSettings()
    {
        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.Development.json"), optional: true);

        var configuration = builder.Build();
        return configuration.Get<Settings>() ?? new Settings();
    }

    private PersistedSettings LoadPersistedSettings()
    {
        try
        {
            if (!File.Exists(_settingsFilePath))
            {
                return new PersistedSettings();
            }

            var json = File.ReadAllText(_settingsFilePath);
            var persisted = JsonSerializer.Deserialize<PersistedSettings>(json, JsonOptions) ?? new PersistedSettings();
            persisted.Values = new Dictionary<string, string?>(persisted.Values ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase);
            return persisted;
        }
        catch (Exception ex)
        {
            Log.Warning(ex, "Failed to load WebUI settings from {Path}. Falling back to environment and appsettings.", _settingsFilePath);
            _isFileUnreadable = true;
            return new PersistedSettings();
        }
    }

    private void SavePersistedSettings(PersistedSettings settings)
    {
        if (_isFileUnreadable && File.Exists(_settingsFilePath))
        {
            File.Copy(_settingsFilePath, _settingsFilePath + ".unreadable", overwrite: true); // it may hold the only Tesla token
        }

        var keepsReplacedToken = _replacedToken != null && !settings.Values.ContainsKey(nameof(Settings.TeslaRefreshToken));
        if (keepsReplacedToken)
        {
            settings = Clone(settings);
            settings.Values[nameof(Settings.TeslaRefreshToken)] = _replacedToken;
            settings.ConfiguredTokenHash = _replacedTokenHash;
        }

        WriteSettingsFile(JsonSerializer.SerializeToUtf8Bytes(settings, JsonOptions));
        _isFileUnreadable = false;
        if (!keepsReplacedToken)
        {
            _replacedToken = null;
        }
    }

    // Written next to the old file and then put in its place: a full disk or a crash must not cost the Tesla token.
    private void WriteSettingsFile(byte[] content)
    {
        var directory = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        var temporaryPath = _settingsFilePath + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(temporaryPath, options))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        try
        {
            File.Move(temporaryPath, _settingsFilePath, overwrite: true);
        }
        catch (IOException) when (File.Exists(_settingsFilePath))
        {
            // A single file mounted into a container cannot be replaced, only written. It is not emptied first:
            // on a full disk it keeps its content.
            using (var stream = new FileStream(_settingsFilePath, FileMode.Open, FileAccess.Write))
            {
                stream.Write(content);
                stream.SetLength(content.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Delete(temporaryPath);
        }
    }

    private static string GetSettingsFilePath()
    {
        const string configDirectory = "/config";
        var directory = Directory.Exists(configDirectory)
            ? configDirectory
            : AppContext.BaseDirectory;

        return Path.Combine(directory, SettingsFileName);
    }

    private static HashSet<string> GetConfiguredJsonKeys()
    {
        var builder = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: true)
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.Development.json"), optional: true);

        var configuration = builder.Build();
        var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var definition in Definitions)
        {
            if (!string.IsNullOrWhiteSpace(configuration[definition.Key]))
            {
                keys.Add(definition.Key);
            }
        }

        if (!string.IsNullOrWhiteSpace(configuration[nameof(Settings.CacheFilePath)]))
        {
            keys.Add(nameof(Settings.CacheDatabasePath));
        }

        return keys;
    }

    private static string GetBaselineSource(AppSettingDefinition definition, HashSet<string> configuredJsonKeys)
    {
        var envValue = GetEnvironmentValue(definition);
        if (!string.IsNullOrWhiteSpace(envValue) && definition.Parse(envValue).Success)
        {
            return "environment";
        }

        return configuredJsonKeys.Contains(definition.Key) ? "appsettings.json" : "default";
    }

    private static string? GetEnvironmentValue(AppSettingDefinition definition)
    {
        foreach (var envVarName in definition.EnvVarNames)
        {
            var value = Environment.GetEnvironmentVariable(envVarName);
            if (value != null)
            {
                // - NAME="value" in the list form of docker-compose.yaml passes the quotes on.
                value = value.Trim();
                return value.Length > 1 && value[0] is '"' or '\'' && value[^1] == value[0] ? value[1..^1].Trim() : value;
            }
        }

        return null;
    }

    private static void NormalizeSettings(Settings settings)
    {
        if (settings.SpeedUnit != "kmh" && settings.SpeedUnit != "mph")
        {
            settings.SpeedUnit = "kmh";
        }

        if (Array.IndexOf(TimeFormats.TimeFormatOptions, settings.TimeFormat) < 0)
        {
            settings.TimeFormat = TimeFormats.DefaultTimeFormat;
        }

        settings.DateFormat = TimeFormats.DatePattern(settings.DateFormat);
        settings.UiBlurPx = Math.Clamp(settings.UiBlurPx, 0, 24);

        if (settings.ExportHwaccel != "auto" && settings.ExportHwaccel != "off")
        {
            settings.ExportHwaccel = "auto";
        }

        if (string.IsNullOrWhiteSpace(settings.CacheDatabasePath))
        {
            if (!string.IsNullOrWhiteSpace(settings.CacheFilePath))
            {
                settings.CacheDatabasePath = Path.ChangeExtension(settings.CacheFilePath, ".db");
            }
            else
            {
                settings.CacheDatabasePath = Path.Combine(AppContext.BaseDirectory, "clips.db");
            }
        }

        if (string.IsNullOrWhiteSpace(settings.ExportRootPath))
        {
            settings.ExportRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot", "exports");
        }

        if (string.IsNullOrWhiteSpace(settings.DecryptedCachePath))
        {
            var cacheDir = Path.GetDirectoryName(settings.CacheDatabasePath);
            settings.DecryptedCachePath = !string.IsNullOrWhiteSpace(cacheDir)
                ? Path.Combine(cacheDir, "decrypted")
                : Path.Combine(AppContext.BaseDirectory, "decrypted");
        }

        // Decrypted copies get the path of the recording and the oldest ones are deleted: never do that where
        // the clips, the database or the exports are.
        var otherFolders = new[] { settings.ClipsRootPath, Path.GetDirectoryName(settings.CacheDatabasePath), settings.ExportRootPath };
        while (otherFolders.Any(folder => !string.IsNullOrWhiteSpace(folder)
            && PathSafety.IsUnder(Path.GetFullPath(settings.DecryptedCachePath), folder)))
        {
            settings.DecryptedCachePath = Path.Combine(settings.DecryptedCachePath, "decrypted");
        }

        if (settings.DecryptedCacheMaxGb <= 0)
        {
            settings.DecryptedCacheMaxGb = 10;
        }

        settings.ExportRetentionHours = Math.Max(0, settings.ExportRetentionHours);

        if (settings.IndexingBatchSize <= 0)
        {
            settings.IndexingBatchSize = 1000;
        }

        if (settings.IndexingMinBatchSize <= 0)
        {
            settings.IndexingMinBatchSize = Math.Min(250, settings.IndexingBatchSize);
        }

        settings.IndexingMinBatchSize = Math.Min(settings.IndexingMinBatchSize, settings.IndexingBatchSize);

        if (settings.IndexingMaxMemoryUtilization <= 0 || settings.IndexingMaxMemoryUtilization > 1)
        {
            settings.IndexingMaxMemoryUtilization = 0.85d;
        }

        if (settings.IndexingMemoryRecoveryDelaySeconds <= 0)
        {
            settings.IndexingMemoryRecoveryDelaySeconds = 5;
        }
    }

    private static void ValidateSettings(Settings settings, bool createDirectories, Dictionary<string, string> errors)
    {
        foreach (var definition in Definitions)
        {
            var error = ValidateSetting(definition.Key, settings, createDirectories);
            if (!string.IsNullOrWhiteSpace(error))
            {
                errors[definition.Key] = error;
            }
        }

        if (settings.IndexingMinBatchSize > settings.IndexingBatchSize)
        {
            errors[nameof(Settings.IndexingMinBatchSize)] = "Minimum batch size cannot exceed batch size.";
        }
    }

    private static string? ValidateSetting(string key, Settings settings, bool createDirectories)
    {
        try
        {
            return key switch
            {
                nameof(Settings.ClipsRootPath) => ValidateClipsRootPath(settings.ClipsRootPath),
                nameof(Settings.CacheDatabasePath) => ValidateFilePath(settings.CacheDatabasePath, createDirectories),
                nameof(Settings.ExportRootPath) => ValidateDirectoryPath(settings.ExportRootPath, createDirectories),
                nameof(Settings.DecryptedCachePath) => ValidateDirectoryPath(settings.DecryptedCachePath, createDirectories),
                _ => null
            };
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    private static string? ValidateClipsRootPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Clips root path is required.";
        }

        var fullPath = Path.GetFullPath(path);
        return Directory.Exists(fullPath)
            ? null
            : $"Clips root path does not exist or is not readable: {fullPath}";
    }

    private static string? ValidateFilePath(string path, bool createDirectories)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Path is required.";
        }

        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            return "Path must include a directory.";
        }

        return EnsureWritableDirectory(directory, createDirectories);
    }

    private static string? ValidateDirectoryPath(string path, bool createDirectories)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "Path is required.";
        }

        return EnsureWritableDirectory(Path.GetFullPath(path), createDirectories);
    }

    private static string? EnsureWritableDirectory(string directory, bool createDirectories)
    {
        if (!Directory.Exists(directory))
        {
            if (!createDirectories)
            {
                return null;
            }

            Directory.CreateDirectory(directory);
        }

        if (!createDirectories)
        {
            return null;
        }

        var testPath = Path.Combine(directory, $".teslacamplayer-write-test-{Guid.NewGuid():N}.tmp");
        File.WriteAllText(testPath, string.Empty);
        File.Delete(testPath);
        return null;
    }

    private static PersistedSettings Clone(PersistedSettings settings)
        => new()
        {
            IsConfigured = settings.IsConfigured,
            ConfiguredTokenHash = settings.ConfiguredTokenHash,
            Values = new Dictionary<string, string?>(settings.Values, StringComparer.OrdinalIgnoreCase)
        };

    private static bool StringEquals(string? left, string? right)
        => string.Equals(left ?? string.Empty, right ?? string.Empty, StringComparison.Ordinal);

    private static AppSettingDefinition? FindDefinition(string key)
        => Definitions.FirstOrDefault(d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase));

    private static int GetCandidateInt(Dictionary<string, string?> overrides, Settings baseline, string key)
    {
        var definition = FindDefinition(key);
        if (definition == null)
        {
            return 0;
        }

        var value = overrides.TryGetValue(key, out var overrideValue)
            ? overrideValue
            : definition.GetValue(baseline);

        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result)
            ? result
            : 0;
    }

    private static AppSettingDefinition[] CreateDefinitions()
        => new[]
        {
            new AppSettingDefinition(
                nameof(Settings.ClipsRootPath),
                "Clips root path",
                "Folder that contains SavedClips, SentryClips, and RecentClips.",
                "text",
                new[] { "ClipsRootPath", "CLIPS_ROOT_PATH" },
                settings => settings.ClipsRootPath,
                (settings, value) => settings.ClipsRootPath = value,
                ParseRequiredString,
                isRequired: true,
                causesClipRefresh: true),
            new AppSettingDefinition(
                nameof(Settings.CacheDatabasePath),
                "Cache database path",
                "SQLite database used for the clip index.",
                "text",
                new[] { "CACHE_DATABASE_PATH", "CacheDatabasePath" },
                settings => settings.CacheDatabasePath,
                (settings, value) => settings.CacheDatabasePath = value,
                ParseRequiredString,
                isRequired: true,
                causesClipRefresh: true),
            new AppSettingDefinition(
                nameof(Settings.EnableDelete),
                "Enable delete",
                "Allow deleting clip folders from the WebUI.",
                "boolean",
                new[] { "ENABLE_DELETE", "EnableDelete" },
                settings => settings.EnableDelete ? "true" : "false",
                (settings, value) => settings.EnableDelete = bool.Parse(value),
                ParseBool),
            new AppSettingDefinition(
                nameof(Settings.UpdateCheck),
                "Check for updates",
                "Ask GitHub for the latest release at most once per day and show a notification when a newer version exists.",
                "boolean",
                new[] { "UPDATE_CHECK", "UpdateCheck" },
                settings => settings.UpdateCheck ? "true" : "false",
                (settings, value) => settings.UpdateCheck = bool.Parse(value),
                ParseBool),
            new AppSettingDefinition(
                nameof(Settings.SpeedUnit),
                "Speed unit",
                "Speed display unit for telemetry overlays.",
                "select",
                new[] { "SPEED_UNIT", "SpeedUnit" },
                settings => settings.SpeedUnit,
                (settings, value) => settings.SpeedUnit = value,
                ParseSpeedUnit,
                options: new[] { "kmh", "mph" }),
            new AppSettingDefinition(
                nameof(Settings.TimeFormat),
                "Time format",
                "12-hour or 24-hour clock for the UI and exported timestamps.",
                "select",
                new[] { "TIME_FORMAT", "TimeFormat" },
                settings => settings.TimeFormat,
                (settings, value) => settings.TimeFormat = value,
                value => ParseOneOf(value, TimeFormats.TimeFormatOptions),
                options: TimeFormats.TimeFormatOptions),
            new AppSettingDefinition(
                nameof(Settings.DateFormat),
                "Date format",
                "Date layout for the UI and exported timestamps.",
                "select",
                new[] { "DATE_FORMAT", "DateFormat" },
                settings => settings.DateFormat,
                (settings, value) => settings.DateFormat = value,
                value => ParseOneOf(value, TimeFormats.DateFormatOptions),
                options: TimeFormats.DateFormatOptions),
            new AppSettingDefinition(
                nameof(Settings.UiBlurPx),
                "Glass blur (px)",
                "Frosted-glass blur radius for the app bar, drawer and control bar. 0 disables.",
                "integer",
                new[] { "UI_BLUR_PX", "UiBlurPx" },
                settings => settings.UiBlurPx.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.UiBlurPx = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 0, max: 24)),
            new AppSettingDefinition(
                nameof(Settings.ExportRootPath),
                "Export root path",
                "Folder where exported videos are written.",
                "text",
                new[] { "EXPORT_ROOT_PATH", "ExportRootPath" },
                settings => settings.ExportRootPath,
                (settings, value) => settings.ExportRootPath = value,
                ParseRequiredString,
                isRequired: true),
            new AppSettingDefinition(
                nameof(Settings.ExportRetentionHours),
                "Export retention hours",
                "Hours to keep exported videos. Use 0 to disable cleanup.",
                "integer",
                new[] { "EXPORT_RETENTION_HOURS", "ExportRetentionHours" },
                settings => settings.ExportRetentionHours.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.ExportRetentionHours = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 0)),
            new AppSettingDefinition(
                nameof(Settings.ExportHwaccel),
                "Export hardware acceleration",
                "auto: use GPU decode/encode when available (NVENC, QuickSync, VAAPI, VideoToolbox). off: always CPU (libx264).",
                "select",
                new[] { "EXPORT_HWACCEL", "ExportHwaccel" },
                settings => settings.ExportHwaccel,
                (settings, value) => settings.ExportHwaccel = value,
                value => ParseOneOf(value, new[] { "auto", "off" }),
                options: new[] { "auto", "off" }),
            new AppSettingDefinition(
                nameof(Settings.IndexingBatchSize),
                "Indexing batch size",
                "Target number of video files processed per indexing batch.",
                "integer",
                new[] { "INDEXING_BATCH_SIZE", "IndexingBatchSize" },
                settings => settings.IndexingBatchSize.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.IndexingBatchSize = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 1)),
            new AppSettingDefinition(
                nameof(Settings.IndexingMinBatchSize),
                "Indexing minimum batch size",
                "Smallest batch size used when memory pressure reduces indexing throughput.",
                "integer",
                new[] { "INDEXING_MIN_BATCH_SIZE", "IndexingMinBatchSize" },
                settings => settings.IndexingMinBatchSize.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.IndexingMinBatchSize = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 1)),
            new AppSettingDefinition(
                nameof(Settings.IndexingMaxMemoryUtilization),
                "Indexing max memory utilization",
                "Memory utilization threshold between 0 and 1 before indexing slows down.",
                "decimal",
                new[] { "INDEXING_MAX_MEMORY_UTILIZATION", "IndexingMaxMemoryUtilization" },
                settings => settings.IndexingMaxMemoryUtilization.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.IndexingMaxMemoryUtilization = double.Parse(value, CultureInfo.InvariantCulture),
                ParseMemoryUtilization),
            new AppSettingDefinition(
                nameof(Settings.IndexingMemoryRecoveryDelaySeconds),
                "Indexing memory recovery delay",
                "Seconds to pause when memory utilization stays above the configured threshold.",
                "integer",
                new[] { "INDEXING_MEMORY_RECOVERY_DELAY_SECONDS", "IndexingMemoryRecoveryDelaySeconds" },
                settings => settings.IndexingMemoryRecoveryDelaySeconds.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.IndexingMemoryRecoveryDelaySeconds = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 1)),
            new AppSettingDefinition(
                nameof(Settings.TeslaRefreshToken),
                "Tesla refresh token",
                "OAuth refresh token used to decrypt encrypted TeslaCam clips. Obtain it once with the tesla-dashcam-decrypt tool; it is stored securely and refreshed automatically.",
                "password",
                new[] { "TESLA_REFRESH_TOKEN", "TeslaRefreshToken" },
                settings => settings.TeslaRefreshToken,
                (settings, value) => settings.TeslaRefreshToken = value,
                ParseOptionalString,
                isSecret: true),
            new AppSettingDefinition(
                nameof(Settings.TeslaAccessToken),
                "Tesla access token (optional)",
                "Pre-obtained bearer token used as-is until it expires (~8h, no auto-refresh). A quick-start alternative to the refresh token; leave blank if you set a refresh token.",
                "password",
                new[] { "TESLA_ACCESS_TOKEN", "TeslaAccessToken" },
                settings => settings.TeslaAccessToken,
                (settings, value) => settings.TeslaAccessToken = value,
                ParseOptionalString,
                isSecret: true),
            new AppSettingDefinition(
                nameof(Settings.DecryptedCachePath),
                "Decrypted cache path",
                "Folder where decrypted copies of encrypted clips are cached. In a folder that also holds the clips, the database or the exports, the subfolder 'decrypted' is used.",
                "text",
                new[] { "DECRYPTED_CACHE_PATH", "DecryptedCachePath" },
                settings => settings.DecryptedCachePath,
                (settings, value) => settings.DecryptedCachePath = value,
                ParseOptionalString),
            new AppSettingDefinition(
                nameof(Settings.DecryptedCacheMaxGb),
                "Decrypted cache max (GB)",
                "Maximum size of the decrypted-clip cache in gigabytes before least-recently-used clips are evicted.",
                "integer",
                new[] { "DECRYPTED_CACHE_MAX_GB", "DecryptedCacheMaxGb" },
                settings => settings.DecryptedCacheMaxGb.ToString(CultureInfo.InvariantCulture),
                (settings, value) => settings.DecryptedCacheMaxGb = int.Parse(value, CultureInfo.InvariantCulture),
                value => ParseInt(value, min: 1))
        };

    private static ParseResult ParseRequiredString(string? value)
    {
        var trimmed = value?.Trim();
        return string.IsNullOrWhiteSpace(trimmed)
            ? ParseResult.Fail("Value is required.")
            : ParseResult.Ok(trimmed);
    }

    private static ParseResult ParseOptionalString(string? value)
        => ParseResult.Ok(value?.Trim() ?? string.Empty);

    private static ParseResult ParseBool(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "1" or "true" or "yes" or "on" => ParseResult.Ok("true"),
            "0" or "false" or "no" or "off" => ParseResult.Ok("false"),
            _ => ParseResult.Fail("Use true or false.")
        };
    }

    private static ParseResult ParseOneOf(string? value, string[] options)
    {
        var trimmed = value?.Trim();
        foreach (var option in options)
        {
            if (string.Equals(trimmed, option, StringComparison.OrdinalIgnoreCase))
            {
                return ParseResult.Ok(option);
            }
        }

        return ParseResult.Fail($"Use one of: {string.Join(", ", options)}.");
    }

    private static ParseResult ParseSpeedUnit(string? value)
    {
        var normalized = value?.Trim().ToLowerInvariant();
        return normalized switch
        {
            "kmh" or "km/h" or "kph" => ParseResult.Ok("kmh"),
            "mph" or "miles" => ParseResult.Ok("mph"),
            _ => ParseResult.Fail("Use kmh or mph.")
        };
    }

    private static ParseResult ParseInt(string? value, int min, int? max = null)
    {
        if (!int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var result) || result < min || (max.HasValue && result > max.Value))
        {
            return ParseResult.Fail(max.HasValue
                ? $"Use an integer between {min} and {max.Value}."
                : $"Use an integer greater than or equal to {min}.");
        }

        return ParseResult.Ok(result.ToString(CultureInfo.InvariantCulture));
    }

    private static ParseResult ParseMemoryUtilization(string? value)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out var result) || result <= 0 || result > 1)
        {
            return ParseResult.Fail("Use a decimal greater than 0 and less than or equal to 1.");
        }

        return ParseResult.Ok(result.ToString(CultureInfo.InvariantCulture));
    }

    private sealed class AppSettingDefinition
    {
        public AppSettingDefinition(
            string key,
            string label,
            string description,
            string inputType,
            string[] envVarNames,
            Func<Settings, string?> getValue,
            Action<Settings, string> applyValue,
            Func<string?, ParseResult> parse,
            bool isRequired = false,
            bool causesClipRefresh = false,
            bool isSecret = false,
            string[]? options = null)
        {
            Key = key;
            Label = label;
            Description = description;
            InputType = inputType;
            EnvVarNames = envVarNames;
            GetValue = settings => getValue(settings) ?? string.Empty;
            ApplyValue = applyValue;
            Parse = parse;
            IsRequired = isRequired;
            CausesClipRefresh = causesClipRefresh;
            IsSecret = isSecret;
            Options = options ?? Array.Empty<string>();
        }

        public string Key { get; }
        public string Label { get; }
        public string Description { get; }
        public string InputType { get; }
        public string[] EnvVarNames { get; }
        public Func<Settings, string> GetValue { get; }
        public Action<Settings, string> ApplyValue { get; }
        public Func<string?, ParseResult> Parse { get; }
        public bool IsRequired { get; }
        public bool CausesClipRefresh { get; }
        public bool IsSecret { get; }
        public string[] Options { get; }
    }

    private readonly record struct ParseResult(bool Success, string? Value, string? Error)
    {
        public static ParseResult Ok(string value) => new(true, value, null);
        public static ParseResult Fail(string error) => new(false, null, error);
    }

    private sealed class PersistedSettings
    {
        public bool IsConfigured { get; set; }

        /// <summary>Which refresh token the environment or appsettings.json had, to notice a new one.</summary>
        public string? ConfiguredTokenHash { get; set; }

        public Dictionary<string, string?> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    }
}
