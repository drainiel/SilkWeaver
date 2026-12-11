// Pure-Unity replacement for the small slice of BepInEx used by Boss Rush.
// No BepInEx/Doorstop: the plugin is bootstrapped from a statically woven GameManager.Awake hook
// (see BossRush/Bootstrap.cs), config lives under Application.persistentDataPath and logging goes
// through UnityEngine.Debug (Player.log).
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using UnityEngine;

namespace BossRush.Compat;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = false)]
public sealed class BepInPlugin : Attribute
{
	public string GUID { get; }

	public string Name { get; }

	public string Version { get; }

	public BepInPlugin(string guid, string name, string version)
	{
		GUID = guid;
		Name = name;
		Version = version;
	}
}

public static class Paths
{
	/// <summary>Root folder for mod data (replaces BepInEx/config): Application.persistentDataPath,
	/// so Boss Rush keeps its files in &lt;persistentDataPath&gt;/BossRush next to the game's own saves.</summary>
	public static string ConfigPath => Application.persistentDataPath;
}

public enum LogLevel
{
	Fatal,
	Error,
	Warning,
	Message,
	Info,
	Debug
}

public sealed class ManualLogSource
{
	public string SourceName { get; }

	public ManualLogSource(string sourceName)
	{
		SourceName = sourceName;
	}

	public void Log(LogLevel level, object data)
	{
		string text = "[" + level.ToString().PadRight(7) + ":" + SourceName + "] " + data;
		switch (level)
		{
		case LogLevel.Fatal:
		case LogLevel.Error:
			UnityEngine.Debug.LogError(text);
			break;
		case LogLevel.Warning:
			UnityEngine.Debug.LogWarning(text);
			break;
		default:
			UnityEngine.Debug.Log(text);
			break;
		}
	}

	public void LogFatal(object data) => Log(LogLevel.Fatal, data);

	public void LogError(object data) => Log(LogLevel.Error, data);

	public void LogWarning(object data) => Log(LogLevel.Warning, data);

	public void LogMessage(object data) => Log(LogLevel.Message, data);

	public void LogInfo(object data) => Log(LogLevel.Info, data);

	public void LogDebug(object data) => Log(LogLevel.Debug, data);
}

public abstract class ConfigEntryBase
{
	public string Section { get; }

	public string Key { get; }

	public string Description { get; }

	internal ConfigFile File { get; }

	protected ConfigEntryBase(ConfigFile file, string section, string key, string description)
	{
		File = file;
		Section = section;
		Key = key;
		Description = description;
	}

	public abstract string Serialize();

	public abstract void Deserialize(string text);
}

public sealed class ConfigEntry<T> : ConfigEntryBase
{
	private T _value;

	public T DefaultValue { get; }

	public T Value
	{
		get => _value;
		set
		{
			_value = value;
			File.OnEntryChanged();
		}
	}

	public object BoxedValue => _value;

	internal ConfigEntry(ConfigFile file, string section, string key, T defaultValue, string description)
		: base(file, section, key, defaultValue != null ? description : description)
	{
		DefaultValue = defaultValue;
		_value = defaultValue;
	}

	public override string Serialize() => Convert.ToString(_value, CultureInfo.InvariantCulture);

	public override void Deserialize(string text)
	{
		try
		{
			Type type = typeof(T);
			object parsed = type.IsEnum ? Enum.Parse(type, text, ignoreCase: true) : Convert.ChangeType(text, type, CultureInfo.InvariantCulture);
			_value = (T)parsed;
		}
		catch (Exception)
		{
			_value = DefaultValue;
		}
	}
}

/// <summary>Minimal INI-style config file stored under Application.persistentDataPath.</summary>
public sealed class ConfigFile
{
	private readonly Dictionary<string, ConfigEntryBase> _entries = new Dictionary<string, ConfigEntryBase>();

	private readonly Dictionary<string, string> _orphans = new Dictionary<string, string>();

	public string ConfigFilePath { get; }

	public bool SaveOnConfigSet { get; set; } = true;

	public ConfigFile(string path, bool saveOnInit)
	{
		ConfigFilePath = path;
		Reload();
		if (saveOnInit)
		{
			Save();
		}
	}

	public ConfigEntry<T> Bind<T>(string section, string key, T defaultValue, string description = null)
	{
		string id = section + "\u0000" + key;
		if (_entries.TryGetValue(id, out ConfigEntryBase existing))
		{
			return (ConfigEntry<T>)existing;
		}
		ConfigEntry<T> entry = new ConfigEntry<T>(this, section, key, defaultValue, description);
		if (_orphans.TryGetValue(id, out string raw))
		{
			entry.Deserialize(raw);
			_orphans.Remove(id);
		}
		_entries[id] = entry;
		if (SaveOnConfigSet)
		{
			Save();
		}
		return entry;
	}

	public void Reload()
	{
		_orphans.Clear();
		if (!System.IO.File.Exists(ConfigFilePath))
		{
			return;
		}
		string section = "";
		foreach (string rawLine in System.IO.File.ReadAllLines(ConfigFilePath))
		{
			string line = rawLine.Trim();
			if (line.Length == 0 || line.StartsWith("#"))
			{
				continue;
			}
			if (line.StartsWith("[") && line.EndsWith("]"))
			{
				section = line.Substring(1, line.Length - 2).Trim();
				continue;
			}
			int eq = line.IndexOf('=');
			if (eq <= 0)
			{
				continue;
			}
			string id = section + "\u0000" + line.Substring(0, eq).Trim();
			string value = line.Substring(eq + 1).Trim();
			if (_entries.TryGetValue(id, out ConfigEntryBase entry))
			{
				entry.Deserialize(value);
			}
			else
			{
				_orphans[id] = value;
			}
		}
	}

	public void Save()
	{
		try
		{
			Directory.CreateDirectory(Path.GetDirectoryName(ConfigFilePath));
			SortedDictionary<string, List<ConfigEntryBase>> bySection = new SortedDictionary<string, List<ConfigEntryBase>>(StringComparer.Ordinal);
			foreach (ConfigEntryBase entry in _entries.Values)
			{
				if (!bySection.TryGetValue(entry.Section, out List<ConfigEntryBase> list))
				{
					list = (bySection[entry.Section] = new List<ConfigEntryBase>());
				}
				list.Add(entry);
			}
			StringBuilder sb = new StringBuilder();
			foreach (KeyValuePair<string, List<ConfigEntryBase>> pair in bySection)
			{
				sb.Append('[').Append(pair.Key).Append("]\n");
				foreach (ConfigEntryBase entry in pair.Value)
				{
					if (!string.IsNullOrEmpty(entry.Description))
					{
						sb.Append("# ").Append(entry.Description.Replace("\n", "\n# ")).Append('\n');
					}
					sb.Append(entry.Key).Append(" = ").Append(entry.Serialize()).Append('\n');
				}
				sb.Append('\n');
			}
			System.IO.File.WriteAllText(ConfigFilePath, sb.ToString());
		}
		catch (Exception ex)
		{
			UnityEngine.Debug.LogWarning("[BossRush] could not save config " + ConfigFilePath + ": " + ex.Message);
		}
	}

	internal void OnEntryChanged()
	{
		if (SaveOnConfigSet)
		{
			Save();
		}
	}
}

/// <summary>Drop-in for BepInEx's BaseUnityPlugin: a plain MonoBehaviour with Logger/Config/Info.</summary>
public abstract class BaseUnityPlugin : MonoBehaviour
{
	private ManualLogSource _logger;

	private ConfigFile _config;

	private BepInPlugin _info;

	public BepInPlugin Info => _info ?? (_info = GetType().GetCustomAttribute<BepInPlugin>() ?? new BepInPlugin(GetType().FullName, GetType().Name, "0.0.0"));

	// Created lazily: Unity forbids most engine API calls from MonoBehaviour constructors.
	public ManualLogSource Logger => _logger ?? (_logger = new ManualLogSource(Info.Name));

	public ConfigFile Config => _config ?? (_config = new ConfigFile(Path.Combine(Paths.ConfigPath, Info.GUID + ".cfg"), saveOnInit: false));
}
