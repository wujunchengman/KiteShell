using System;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using KiteShell.Models;

namespace KiteShell.Services;

/// <summary>
/// 应用级设置的持久化存储（settings.json）。与其它配置一样采用临时文件 + 原子替换写入。
/// </summary>
public sealed class AppSettingsStore
{
    private static readonly JsonTypeInfo<AppSettings> SettingsTypeInfo =
        AppJson.TypeInfo<AppSettings>();

    private readonly string _path;

    public AppSettingsStore(string path)
    {
        _path = path;
        Settings = new AppSettings();
    }

    public AppSettings Settings { get; private set; }

    public event Action? Changed;

    public void Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var loaded = JsonSerializer.Deserialize(File.ReadAllText(_path), SettingsTypeInfo);
                if (loaded is not null)
                {
                    loaded.Normalize();
                    Settings = loaded;
                }
            }
        }
        catch
        {
            // 配置损坏时回退默认值，不阻塞启动。
            Settings = new AppSettings();
        }
    }

    public void Save()
    {
        Settings.Normalize();
        AppPaths.EnsureDataDirectory();
        var json = JsonSerializer.Serialize(Settings, SettingsTypeInfo);
        var temp = _path + ".tmp";
        File.WriteAllText(temp, json);
        File.Move(temp, _path, overwrite: true);
        Changed?.Invoke();
    }

    /// <summary>用新设置替换当前值并落盘；落盘失败时抛出，由调用方提示。</summary>
    public void Update(AppSettings settings)
    {
        Settings = settings;
        Save();
    }
}
