using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FlowDesk.Core.Models;

namespace FlowDesk.App.Services;

/// <summary>
/// Persists application settings and trusted peer fingerprints in %LocalAppData%\FlowDesk\
/// encrypted at rest with Windows DPAPI (CurrentUser scope).
/// </summary>
public sealed class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public string AppDataDirectory { get; }
    private readonly string _settingsPath;

    public SettingsStore()
    {
        AppDataDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FlowDesk");
        _settingsPath = Path.Combine(AppDataDirectory, "settings.dpapi.json");
    }

    public AppSettings Load()
    {
        Directory.CreateDirectory(AppDataDirectory);

        AppSettings? settings = null;
        if (File.Exists(_settingsPath))
        {
            try
            {
                byte[] encrypted = File.ReadAllBytes(_settingsPath);
                byte[] plain = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
                settings = JsonSerializer.Deserialize<AppSettings>(Encoding.UTF8.GetString(plain), JsonOptions);
            }
            catch
            {
                settings = null;
            }
        }

        settings ??= new AppSettings();
        if (settings.LocalDeviceId == Guid.Empty)
        {
            settings.LocalDeviceId = Guid.NewGuid();
        }
        if (string.IsNullOrWhiteSpace(settings.LocalDeviceName))
        {
            settings.LocalDeviceName = Environment.MachineName;
        }
        if (string.IsNullOrWhiteSpace(settings.ReceivedFilesFolder))
        {
            settings.ReceivedFilesFolder = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
                "Downloads",
                "FlowDesk Received");
        }
        Directory.CreateDirectory(settings.ReceivedFilesFolder);
        return settings;
    }

    public void Save(AppSettings settings)
    {
        Directory.CreateDirectory(AppDataDirectory);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        byte[] plain = Encoding.UTF8.GetBytes(json);
        byte[] encrypted = ProtectedData.Protect(plain, null, DataProtectionScope.CurrentUser);
        File.WriteAllBytes(_settingsPath, encrypted);
    }
}
