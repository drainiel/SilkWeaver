using System;
using BossRush.Compat;
using UnityEngine;

namespace BossRush;

/// <summary>
/// Replaces the BepInEx chainloader: SilkWeaver weaves <see cref="Prefix"/> into the very top of
/// GameManager.Awake, which creates the persistent Boss Rush manager object and enables menu gates
/// before GameManager.Awake and UIManager.Start run.
/// </summary>
[HarmonyPatch(typeof(GameManager), "Awake")]
[Ungated]
public static class Bootstrap
{
	private static bool _created;

	[HarmonyPrefix]
	public static void Prefix()
	{
		try
		{
			Init();
		}
		catch (Exception ex)
		{
			Debug.LogError("[Boss Rush] Bootstrap.Prefix failed: " + ex);
		}
	}

	public static void Init()
	{
		if (_created && (bool)Plugin.Instance)
		{
			if (!Isolation.MenuOn)
			{
				Isolation.EnableMenu();
			}
			return;
		}
		try
		{
			_created = true;
			GameObject go = new GameObject("BossRush_Manager");
			UnityEngine.Object.DontDestroyOnLoad(go);
			Plugin plugin = go.AddComponent<Plugin>();
			if ((bool)plugin)
			{
				plugin.EnsureInitialized();
			}
			if (!Isolation.MenuOn)
			{
				Isolation.EnableMenu();
			}
		}
		catch (Exception ex)
		{
			Debug.LogError("[Boss Rush] bootstrap failed: " + ex);
		}
	}
}
