using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using JsyOs.Core.Abstractions;
using JsyOs.Core.Models;

namespace JsyOs.Core.Services;

public sealed class SettingsService : ISettingsService
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter() }
    };

    private readonly string _settingsFilePath;
    private readonly ILogService? _log;
    private readonly SemaphoreSlim _ioLock = new(1, 1);
    private AppSettings _current = new();

    public SettingsService(string? settingsFilePath = null, ILogService? log = null)
    {
        _settingsFilePath = string.IsNullOrWhiteSpace(settingsFilePath)
            ? AppPaths.SettingsFilePath
            : Path.GetFullPath(settingsFilePath);
        _log = log;
    }

    public AppSettings Current => Volatile.Read(ref _current);

    public async Task<AppSettings> LoadAsync(CancellationToken ct = default)
    {
        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureParentDirectory();

            if (!File.Exists(_settingsFilePath))
            {
                var defaults = new AppSettings();
                await WriteAtomicallyAsync(defaults, ct).ConfigureAwait(false);
                Volatile.Write(ref _current, defaults);
                _log?.Info("Settings", $"Created default settings at '{_settingsFilePath}'.");
                return defaults;
            }

            string json = await File.ReadAllTextAsync(_settingsFilePath, ct).ConfigureAwait(false);
            var loaded = string.IsNullOrWhiteSpace(json)
                ? new AppSettings()
                : JsonSerializer.Deserialize<AppSettings>(json, JsonOptions) ?? new AppSettings();

            loaded.ExtraUserBackupPaths ??= new List<string>();
            loaded.DefaultUnattend ??= new UnattendOptions();
            Volatile.Write(ref _current, loaded);
            return loaded;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log?.Warn("Settings", $"Failed to load '{_settingsFilePath}': {ex.Message}. Falling back to defaults.");
            var fallback = new AppSettings();
            Volatile.Write(ref _current, fallback);
            return fallback;
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(settings);

        await _ioLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            EnsureParentDirectory();
            await WriteAtomicallyAsync(settings, ct).ConfigureAwait(false);
            Volatile.Write(ref _current, settings);
            _log?.Info("Settings", $"Saved settings to '{_settingsFilePath}'.");
        }
        finally
        {
            _ioLock.Release();
        }
    }

    public void ResetToDefaults()
    {
        _ioLock.Wait();
        try
        {
            EnsureParentDirectory();
            var defaults = new AppSettings();
            string json = JsonSerializer.Serialize(defaults, JsonOptions);
            WriteTextAtomically(json);
            Volatile.Write(ref _current, defaults);
            _log?.Info("Settings", $"Reset settings to defaults at '{_settingsFilePath}'.");
        }
        finally
        {
            _ioLock.Release();
        }
    }

    private void EnsureParentDirectory()
    {
        string? dir = Path.GetDirectoryName(_settingsFilePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }
    }

    private async Task WriteAtomicallyAsync(AppSettings settings, CancellationToken ct)
    {
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        string tempPath = _settingsFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            await File.WriteAllTextAsync(tempPath, json, ct).ConfigureAwait(false);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup error */ }
            }
        }
    }

    private void WriteTextAtomically(string json)
    {
        string tempPath = _settingsFilePath + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, json);
            File.Move(tempPath, _settingsFilePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* ignore cleanup error */ }
            }
        }
    }
}
