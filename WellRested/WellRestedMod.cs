using System;
using System.Collections;
using System.Collections.Generic;
using HarmonyLib;
using UnityEngine;
using UnityEngine.UI;

namespace WellRested
{
    public class WellRestedMod : Mod
    {
        // --- Config ---
        public const int BuffId = 500101;
        public const string IconFileName = "well_rested_icon.png";
        public const float BonusHealthAmount = 20f;
        public const float BuffDurationSeconds = 180f;
        public const float defaultDrainMultiplier = 1.0f;
        public const float buffDrainMultiplier = 0.6f;

        public static float currentDrainMultiplier = defaultDrainMultiplier;

        internal const BuffType CustomBuffType = (BuffType)BuffId;
        internal const BuffDisplayType CustomDisplayType = (BuffDisplayType)BuffId;

        private static Network_Player _activePlayer;
        private static Buff _activeBuff;
        private static readonly HashSet<Stat_Consumable> LocalConsumables = new HashSet<Stat_Consumable>();
        private static AccessTools.FieldRef<Buff, float> _getTimer;

        internal static AccessTools.FieldRef<BuffDisplayObject, Image> GetRingImage;
        internal static SO_Buff BuffAsset;
        internal static Sprite IconSprite;
        internal static bool IsModLoaded { get; private set; }

        private Texture2D _iconTexture;
        private Harmony _harmony;

        public static bool IsLocalBuffActive =>
            _activePlayer != null &&
            ComponentManager<Raft_Network>.Value?.GetLocalPlayer() == _activePlayer;

        public void Start()
        {
            try
            {
                _getTimer = AccessTools.FieldRefAccess<Buff, float>("durationTimer");
                GetRingImage = AccessTools.FieldRefAccess<BuffDisplayObject, Image>("radialImage");

                IconSprite = LoadEmbeddedSprite(IconFileName, out _iconTexture);

                BuffAsset = ScriptableObject.CreateInstance<SO_Buff>();
                BuffAsset.name = $"WellRested_{BuffId}";
                BuffAsset.hideFlags = HideFlags.HideAndDontSave;

                Traverse t = Traverse.Create(BuffAsset);
                t.Field("uniqueBuffIndex").SetValue((uint)BuffId);
                t.Field("buffType").SetValue(CustomBuffType);
                t.Field("buffDisplayType").SetValue(CustomDisplayType);
                t.Field("buffDuration").SetValue(BuffDurationSeconds);
                t.Field("canStack").SetValue(false);
                t.Field("resetDurationOnSameBuffType").SetValue(true);

                _harmony = new Harmony("com.wellrested.raftmod");
                _harmony.PatchAll(typeof(WellRestedMod).Assembly);

                IsModLoaded = true;
                Log("WellRested loaded.");
            }
            catch (Exception ex)
            {
                Debug.LogError($"[WellRested] Failed to initialize: {ex}");
                OnModUnload();
            }
        }


        public void OnModUnload()
        {
            IsModLoaded = false;

            if (BuffAsset != null)
            {
                foreach (BuffManager mgr in Resources.FindObjectsOfTypeAll<BuffManager>())
                {
                    if (mgr != null && mgr.gameObject.scene.IsValid() && IsBuffActive(mgr))
                    {
                        try { mgr.RemoveBuffDuration(CustomBuffType); }
                        catch (Exception ex) { Debug.LogWarning($"[WellRested] Failed to strip buff: {ex.Message}"); }
                    }
                }
            }

            if (_harmony != null)
            {
                _harmony.UnpatchAll(_harmony.Id);
                _harmony = null;
            }

            ResetState();

            if (BuffAsset != null)
            {
                Destroy(BuffAsset);
                BuffAsset = null;
            }

            if (IconSprite != null)
            {
                Destroy(IconSprite);
                IconSprite = null;
            }

            if (_iconTexture != null)
            {
                Destroy(_iconTexture);
                _iconTexture = null;
            }

            _getTimer = null;
            GetRingImage = null;

            Log("WellRested unloaded.");
        }

        private Sprite LoadEmbeddedSprite(string fileName, out Texture2D texture)
        {
            texture = null;
            byte[] bytes = GetEmbeddedFileBytes(fileName);
            if (bytes == null || bytes.Length == 0)
            {
                Debug.LogWarning($"[WellRested] '{fileName}' not found. Continuing without icon.");
                return null;
            }

            Texture2D tex = new Texture2D(2, 2, TextureFormat.RGBA32, false);
            if (!ImageConversion.LoadImage(tex, bytes))
            {
                Destroy(tex);
                Debug.LogWarning($"[WellRested] Failed to decode '{fileName}'. Continuing without icon.");
                return null;
            }

            tex.wrapMode = TextureWrapMode.Clamp;
            tex.filterMode = FilterMode.Bilinear;
            tex.hideFlags = HideFlags.HideAndDontSave;

            Sprite sprite = Sprite.Create(
                tex,
                new Rect(0f, 0f, tex.width, tex.height),
                new Vector2(0.5f, 0.5f),
                100f
            );
            sprite.hideFlags = HideFlags.HideAndDontSave;

            texture = tex;
            return sprite;
        }

        // --- Buff callbacks & logic ---
        internal static void GrantBonusHealth(PlayerStats stats)
        {
            if (stats == null || stats.stat_BonusHealth == null) return;

            Stat_Health bonus = stats.stat_BonusHealth;
            Stat target = bonus.statTarget;

            if (bonus.Max < BonusHealthAmount)
                bonus.SetMaxValue(BonusHealthAmount);
            if (target != null && target.Max < bonus.Max)
                target.SetMaxValue(bonus.Max);

            bonus.Value = Mathf.Max(bonus.Value, BonusHealthAmount);
            if (target != null)
                target.Value = bonus.Value;
        }

        internal static void ApplyBuff(Network_Player plr)
        {
            GrantBonusHealth(plr.Stats);
            WellRestedMod.currentDrainMultiplier = buffDrainMultiplier;
        }

        internal static void OnBuffStart(Buff buff, BuffManager mgr)
        {
            if (!(mgr is PlayerBuffManager playerMgr) || playerMgr.player == null || !playerMgr.player.IsLocalPlayer)
                return;

            _activePlayer = playerMgr.player;
            _activeBuff = buff;
            CacheLocalConsumables(_activePlayer);

            WellRestedMod.currentDrainMultiplier = buffDrainMultiplier;

            if (!Patch_RGD_Player_RestorePlayer.IsRestoring)
            {
                GrantBonusHealth(_activePlayer.Stats);
            }
        }

        // Add a variable for checking if the save is loading (buff is being reapplied)
        [HarmonyPatch(typeof(RGD_Player), nameof(RGD_Player.RestorePlayer))]
        public static class Patch_RGD_Player_RestorePlayer
        {
            private static int _restoreDepth;
            public static bool IsRestoring => _restoreDepth > 0;

            public static void Prefix() => _restoreDepth++;
            public static void Finalizer() => _restoreDepth = Math.Max(0, _restoreDepth - 1);
        }

        internal static void OnBuffEnd(Buff buff, BuffManager mgr)
        {
            // If manager was destroyed, mgr may be null; only reset if this is the active buff instance
            if (mgr is PlayerBuffManager playerMgr && playerMgr.player != _activePlayer)
                return;

            if (buff == null || _activeBuff == null || ReferenceEquals(buff, _activeBuff))
                ResetState();
        }

        public static void TriggerWellRested()
        {
            if (!IsModLoaded || BuffAsset == null)
                return;

            Network_Player player = ComponentManager<Raft_Network>.Value?.GetLocalPlayer();
            if (player == null || player.Stats == null || player.Stats.IsDead)
                return;

            PlayerBuffManager buffMgr = player.GetComponent<PlayerBuffManager>();
            if (buffMgr == null) return;

            Buff applied = buffMgr.AddBuff(BuffAsset);

            // AddBuff returns null when refreshing an already-active non-stacking buff
            if (applied == null && IsBuffActive(buffMgr))
            {
                _activePlayer = player;
                CacheLocalConsumables(player);
                ApplyBuff(player);
            }
        }

        private static bool IsBuffActive(BuffManager mgr)
        {
            if (mgr == null || mgr.buffs == null) return false;

            for (int i = 0; i < mgr.buffs.Count; i++)
            {
                Buff b = mgr.buffs[i];
                if (b != null && b.Asset != null && b.Asset.BuffType == CustomBuffType)
                    return true;
            }
            return false;
        }

        internal static bool IsLocalConsumableStat(Stat_Consumable stat) =>
            stat != null && IsLocalBuffActive && LocalConsumables.Contains(stat);

        // cache so i can check if the buff only applies to the local player
        private static void CacheLocalConsumables(Network_Player player)
        {
            LocalConsumables.Clear();
            if (player == null || player.Stats == null) return;

            AddBonusConsumables(player.Stats.stat_hunger);
            AddBonusConsumables(player.Stats.stat_thirst);
        }

        private static void AddBonusConsumables(Stat_Bonus_Consumable bonusStat)
        {
            if (bonusStat == null) return;
            if (bonusStat.normalConsumable != null) LocalConsumables.Add(bonusStat.normalConsumable);
            if (bonusStat.bonusConsumable != null) LocalConsumables.Add(bonusStat.bonusConsumable);
            if (bonusStat.Normal is Stat_Consumable n) LocalConsumables.Add(n);
            if (bonusStat.Bonus is Stat_Consumable b) LocalConsumables.Add(b);
        }

        private static void ResetState()
        {
            _activePlayer = null;
            _activeBuff = null;
            LocalConsumables.Clear();
            WellRestedMod.currentDrainMultiplier = WellRestedMod.defaultDrainMultiplier;
        }
    }

    // --- Custom Buff Hooks To Register ---

    [HarmonyPatch(typeof(SO_Buff), "GetPlayerBuff")]
    internal static class Patch_SO_Buff_GetPlayerBuff
    {
        public static bool Prefix(SO_Buff __instance, ref Buff __result)
        {
            if (WellRestedMod.BuffAsset == null || __instance != WellRestedMod.BuffAsset) return true;
            __result = new Buff();
            return false;
        }
    }

    [HarmonyPatch(typeof(BuffManager), "GetBuffFromIndex")]
    internal static class Patch_BuffManager_GetBuffFromIndex
    {
        public static bool Prefix(int uniqueBuffIndex, ref SO_Buff __result)
        {
            if (WellRestedMod.BuffAsset == null || uniqueBuffIndex != WellRestedMod.BuffId) return true;
            __result = WellRestedMod.BuffAsset;
            return false;
        }
    }

    [HarmonyPatch(typeof(BuffDisplayer), "GetSpriteFromLibrary")]
    internal static class Patch_BuffDisplayer_GetSpriteFromLibrary
    {
        public static bool Prefix(BuffDisplayType type, ref Sprite __result)
        {
            if (WellRestedMod.BuffAsset == null || type != WellRestedMod.CustomDisplayType) return true;
            __result = WellRestedMod.IconSprite;
            return false;
        }
    }

    [HarmonyPatch(typeof(BuffDisplayer), "DisplayBuff")]
    internal static class Patch_BuffDisplayer_DisplayBuff
    {
        public static void Postfix(BuffDisplayType type, BuffDisplayObject __result, Color ___goodColor)
        {
            if (__result == null || WellRestedMod.BuffAsset == null || type != WellRestedMod.CustomDisplayType) return;
            Image ring = WellRestedMod.GetRingImage?.Invoke(__result);
            if (ring != null) ring.color = ___goodColor;
        }
    }

    [HarmonyPatch(typeof(Buff), "OnBuffApplied")]
    internal static class Patch_Buff_OnBuffApplied
    {
        public static void Postfix(Buff __instance, BuffManager buffmanager)
        {
            if (WellRestedMod.BuffAsset != null && __instance != null && __instance.Asset == WellRestedMod.BuffAsset)
                WellRestedMod.OnBuffStart(__instance, buffmanager);
        }
    }

    [HarmonyPatch(typeof(Buff), "OnBuffRemoved")]
    internal static class Patch_Buff_OnBuffRemoved
    {
        public static void Postfix(Buff __instance, BuffManager buffmanager)
        {
            if (WellRestedMod.BuffAsset != null && __instance != null && __instance.Asset == WellRestedMod.BuffAsset)
                WellRestedMod.OnBuffEnd(__instance, buffmanager);
        }
    }

    // --- Slumber hooks ---

    [HarmonyPatch(typeof(BedManager), "Slumber")]
    public static class Patch_BedManager_Slumber
    {
        public static void Postfix(ref IEnumerator __result)
        {
            if (__result == null) return;
            __result = WrapSlumber(__result);
        }

        private static IEnumerator WrapSlumber(IEnumerator original)
        {
            Network_Player player = ComponentManager<Raft_Network>.Value?.GetLocalPlayer();

            bool wasInBed = player != null &&
                            player.BedComponent != null &&
                            player.BedComponent.Sleeping &&
                            player.BedComponent.CurrentBed != null;

            bool startedDuringDay = IsDaytime();

            while (original.MoveNext())
                yield return original.Current;

            if (!WellRestedMod.IsModLoaded || !wasInBed || startedDuringDay)
                yield break;

            SO_GameModeValue modeValue = GameModeValueManager.GetCurrentGameModeValue();
            if (modeValue == null || modeValue.gameMode == GameMode.Creative)
                yield break;

            WellRestedMod.TriggerWellRested();
        }

        private static bool IsDaytime() {
            return ComponentManager<Network_Host>.Value.skyController.IsDaytime;
        }
    }

    [HarmonyPatch(typeof(Stat_Consumable), nameof(Stat_Consumable.LostPerSecond), MethodType.Getter)]
    public static class Patch_StatConsumable_LostPerSecond
    {
        public static void Postfix(Stat_Consumable __instance, ref float __result)
        {
            if (WellRestedMod.IsLocalConsumableStat(__instance))
                __result *= WellRestedMod.currentDrainMultiplier;
        }
    }
}