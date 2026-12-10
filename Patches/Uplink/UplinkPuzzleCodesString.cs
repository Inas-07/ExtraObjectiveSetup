using BepInEx.Unity.IL2CPP;
using ExtraObjectiveSetup.BaseClasses.CustomTerminalDefinition;
using ExtraObjectiveSetup.Expedition;
using ExtraObjectiveSetup.Tweaks.TerminalTweak;
using ExtraObjectiveSetup.Utils;
using GTFO.API;
using HarmonyLib;
using LevelGeneration;
using SNetwork;
using System;
using System.Collections.Generic;

namespace ExtraObjectiveSetup.Patches.Uplink
{
    /// <summary>
    /// Vanilla lays the uplink codes out for exactly 6 candidates of 4 letters each, and builds the
    /// password of linker-job terminals with the vanilla word length. Both are rewritten here, and
    /// both are skipped together when Autogen or LongerCodes is installed.
    /// </summary>
    [HarmonyPatch]
    internal static class UplinkPuzzleCodesString
    {
        private static readonly Dictionary<IntPtr, EOSTerminalUtils.PasswordBuildRecord> eosManagedPasswordLinkers = new();

        static UplinkPuzzleCodesString()
        {
            LevelAPI.OnBuildStart += ClearManagedLinkers;
            LevelAPI.OnLevelCleanup += ClearManagedLinkers;
        }

        private static void ClearManagedLinkers()
        {
            eosManagedPasswordLinkers.Clear();
        }

        // Autogen and LongerCodes replace the same generator, leave their layout alone
        [HarmonyPrepare]
        private static bool PreparePatches()
        {
            var plugins = IL2CPPChainloader.Instance.Plugins;
            return !plugins.ContainsKey(SerialGeneratorManager.AUTOGEN_GUID)
                && !plugins.ContainsKey(SerialGeneratorManager.LONGERCODES_GUID);
        }

        [HarmonyPatch(typeof(TerminalUplinkPuzzle), nameof(TerminalUplinkPuzzle.GetCodesString))]
        [HarmonyPrefix]
        [HarmonyPriority(Priority.HigherThanNormal)]
        [HarmonyWrapSafe]
        public static bool TerminalUplinkPuzzle_GetCodesString(ref string __result, TerminalUplinkPuzzleRound round, bool newLine = false) // newLine = isLogfile
        {
            int candidatesCount = round.Codes.Count;
            int wordLength = round.Codes[0].Length;
            bool customWord = candidatesCount > 6 || wordLength > 4;
            bool hyphenated = round.Prefixes[0].Contains('-');
            string delimiter = hyphenated ? " | " : " - ";
            string text = customWord && !newLine ? "\n" : string.Empty;

            int perLine = 3;
            int perLog = 3;
            if (customWord)
            {
                int entryLength = round.Prefixes[0].Length + 1 + wordLength;
                int maxPerLine = (68 + 3) / (entryLength + 3);
                int maxPerLog = (42 + 2) / (entryLength + 2);
                perLine = FitEntries(candidatesCount, maxPerLine);
                perLog = FitEntries(candidatesCount, maxPerLog);
            }

            for (int index = 0; index < round.Codes.Length; index++)
            {
                text += $"<color=orange>{round.Prefixes[index]}</color>:{round.Codes[index]}";
                if (index >= round.Codes.Length - 1)
                    continue;

                if (newLine)
                    text += ((index + 1) % perLog) != 0 ? "  " : "\n";
                else
                    text += ((index + 1) % perLine) != 0 ? delimiter : "\n";
            }

            __result = text;
            return false;
        }

        private static int FitEntries(int count, int max)
        {
            if (max < 3)
                return System.Math.Max(1, max);

            for (int n = System.Math.Min(max, count - 1); n > 3; n--)
                if (count % n == 0)
                    return n;

            return 3;
        }

        [HarmonyPatch(typeof(LG_TerminalPasswordLinkerJob), nameof(LG_TerminalPasswordLinkerJob.Build))]
        [HarmonyPrefix]
        [HarmonyWrapSafe]
        private static bool Pre_TerminalPasswordLinkerBuild(LG_TerminalPasswordLinkerJob __instance, ref bool __result)
        {
            if (__instance == null || __instance.m_lockedTerminal == null)
                return true;

            if (!ExpeditionDefinitionManager.Current.TryGetTerminalDefinitionFromInstance(__instance.m_lockedTerminal, out var def))
                return true;

            var zoneSelections = new List<List<CustomTerminalZoneSelectionData>>();
            if (__instance.m_zoneSelectionDatas != null)
            {
                foreach (var range in __instance.m_zoneSelectionDatas)
                {
                    if (range == null) continue;
                    var managedRange = new List<CustomTerminalZoneSelectionData>();
                    foreach (var zone in range)
                    {
                        if (zone == null) continue;
                        managedRange.Add(new CustomTerminalZoneSelectionData()
                        {
                            DimensionIndex = def.DimensionIndex,
                            LayerType = def.LayerType,
                            LocalIndex = zone.LocalIndex,
                            SeedType = zone.SeedType,
                            TerminalIndex = zone.TerminalIndex,
                            StaticSeed = zone.StaticSeed
                        });
                    }

                    if (managedRange.Count > 0)
                    {
                        zoneSelections.Add(managedRange);
                    }
                }
            }

            var passwordData = new TerminalPasswordData()
            {
                PasswordProtected = true,
                Password = string.Empty,
                PasswordHintText = __instance.m_lockedTerminal.StartStateData?.PasswordHintText ?? "Password Required.",
                GeneratePassword = true,
                PasswordPartCount = Math.Max(1, __instance.m_passwordParts),
                ShowPasswordLength = __instance.m_showPasswordLength,
                ShowPasswordPartPositions = __instance.m_showPasswordPartPositions,
                PasswordWordLength = def.PasswordWordLength,
                TerminalZoneSelectionDatas = zoneSelections
            };

            bool built = EOSTerminalUtils.TryBuildPassword(__instance.m_lockedTerminal, passwordData, out var record);
            if (built && record != null)
            {
                eosManagedPasswordLinkers[__instance.Pointer] = record;
            }
            else
            {
                // Record failed build so checkpoint recall never falls through to uninitialized vanilla scatter.
                eosManagedPasswordLinkers[__instance.Pointer] = new EOSTerminalUtils.PasswordBuildRecord
                {
                    Data = passwordData,
                    BuildFailed = true
                };
            }

            // Always return true to LG_Factory so permanent configuration errors do not stall level generation.
            __result = true;
            return false;
        }

        [HarmonyPatch(typeof(LG_TerminalPasswordLinkerJob), nameof(LG_TerminalPasswordLinkerJob.GeneratePasswordsAndScatterParts))]
        [HarmonyPrefix]
        [HarmonyWrapSafe]
        private static bool Pre_GeneratePasswordsAndScatterParts(LG_TerminalPasswordLinkerJob __instance)
        {
            if (__instance == null || !eosManagedPasswordLinkers.TryGetValue(__instance.Pointer, out var record))
                return true;

            if (record.BuildFailed)
                return false;

            EOSTerminalUtils.RebuildPasswordOnSameTerminals(__instance.m_lockedTerminal, record, CheckpointManager.CheckpointUsage);
            return false;
        }

        [HarmonyPatch(typeof(LG_ComputerTerminal), nameof(LG_ComputerTerminal.OnPostRecall))]
        [HarmonyPostfix]
        [HarmonyWrapSafe]
        private static void Post_OnPostRecall(LG_ComputerTerminal __instance, eBufferType bufferType)
        {
            if (bufferType != eBufferType.DropIn || __instance == null || __instance.m_passwordLinkerJob == null)
                return;

            if (!eosManagedPasswordLinkers.TryGetValue(__instance.m_passwordLinkerJob.Pointer, out var record) || record.BuildFailed)
                return;

            int checkpointUsage = CheckpointManager.CheckpointUsage;
            if (checkpointUsage > record.LastAppliedCheckpointUsage)
            {
                // Preserve the authoritative lock state restored by DropIn so an already-unlocked
                // terminal is never re-locked when syncing post-recall password logs.
                EOSTerminalUtils.RebuildPasswordOnSameTerminals(__instance, record, checkpointUsage, lockTerminal: __instance.IsPasswordProtected);
            }
        }
    }
}
