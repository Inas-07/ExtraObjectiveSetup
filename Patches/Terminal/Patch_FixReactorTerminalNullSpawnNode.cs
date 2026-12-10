using AIGraph;
using ExtraObjectiveSetup.Utils;
using GameData;
using GTFO.API;
using HarmonyLib;
using Il2CppInterop.Runtime.InteropTypes.Arrays;
using LevelGeneration;
using Localization;
using System;
using System.Collections.Generic;

namespace ExtraObjectiveSetup.Patches.Terminal
{
    [HarmonyPatch]
    internal static class Patch_FixReactorTerminalNullSpawnNode
    {
        private static readonly Dictionary<IntPtr, List<EOSTerminalUtils.WrittenPasswordLog>> vanillaScatterWrittenLogs = new();

        static Patch_FixReactorTerminalNullSpawnNode()
        {
            LevelAPI.OnBuildStart += ClearVanillaScatterLogs;
            LevelAPI.OnLevelCleanup += ClearVanillaScatterLogs;
        }

        private static void ClearVanillaScatterLogs()
        {
            vanillaScatterWrittenLogs.Clear();
        }

        [HarmonyPrefix]
        [HarmonyWrapSafe]
        [HarmonyPatch(typeof(LG_ComputerTerminal), nameof(LG_ComputerTerminal.SpawnNode), MethodType.Getter)]
        private static bool Pre(LG_ComputerTerminal __instance, ref AIG_CourseNode __result)
        {
            if (__instance == null)
            {
                __result = null;
                return false;
            }

            if (__instance.m_terminalItem == null)
            {
                __result = __instance.ConnectedReactor != null ? __instance.ConnectedReactor.SpawnNode : null;
                return false;
            }

            if (__instance.ConnectedReactor != null && __instance.m_terminalItem.SpawnNode == null)
            {
                __result = __instance.ConnectedReactor.SpawnNode;
                return false;
            }

            return true;
        }

        /// <summary>
        /// Prevents vanilla GeneratePasswordsAndScatterParts from locking a terminal with an
        /// unobtainable password when zero valid backup terminals exist in m_terminalsWithPasswordParts.
        /// Runs at lower priority so EOS-managed linkers handle themselves first.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyPriority(Priority.Low)]
        [HarmonyWrapSafe]
        [HarmonyPatch(typeof(LG_TerminalPasswordLinkerJob), nameof(LG_TerminalPasswordLinkerJob.GeneratePasswordsAndScatterParts))]
        private static bool Pre_GeneratePasswordsAndScatterParts_EmptyGuard(LG_TerminalPasswordLinkerJob __instance)
        {
            if (__instance == null)
                return true;

            var targets = __instance.m_terminalsWithPasswordParts;
            bool hasValidTarget = false;
            if (targets != null)
            {
                for (int i = 0; i < targets.Count; i++)
                {
                    if (targets[i] != null)
                    {
                        hasValidTarget = true;
                        break;
                    }
                }
            }

            if (!hasValidTarget)
            {
                EOSLogger.Error($"GeneratePasswordsAndScatterParts: no valid backup terminals for {__instance.m_lockedTerminal?.PublicName ?? "<null>"}, skipping lock to prevent soft-lock.");
                return false;
            }

            return true;
        }

        /// <summary>
        /// Safety net for vanilla ScatterPassword (including when no EOS terminal definition matches
        /// or when Autogen/LongerCodes skips UplinkPuzzleCodesString): only intercepts when at least
        /// one backup terminal is missing SpawnNode or its zone, so vanilla crashes are avoided without
        /// altering normal vanilla behavior.
        /// </summary>
        [HarmonyPrefix]
        [HarmonyWrapSafe]
        [HarmonyPatch(typeof(LG_TerminalPasswordLinkerJob), nameof(LG_TerminalPasswordLinkerJob.ScatterPassword))]
        private static bool Pre_ScatterPassword_NullSpawnNodeGuard(
            LG_ComputerTerminal lockedTerminal,
            Il2CppSystem.Collections.Generic.List<LG_ComputerTerminal> availableTerminals,
            Il2CppStringArray splitPassword,
            Il2CppStructArray<int> logIds,
            bool showPasswordPartPositions,
            string emptyPasswordPart,
            ref string passwordHelpText)
        {
            if (availableTerminals == null || splitPassword == null || lockedTerminal == null)
                return true;

            bool hasNullSpawnZone = false;
            var validTerminals = new List<LG_ComputerTerminal>(availableTerminals.Count);
            for (int i = 0; i < availableTerminals.Count; i++)
            {
                var t = availableTerminals[i];
                if (t == null) continue;
                validTerminals.Add(t);
                if (t.SpawnNode?.m_zone == null)
                {
                    hasNullSpawnZone = true;
                }
            }

            if (!hasNullSpawnZone)
                return true;

            int partCount = splitPassword.Length;
            if (partCount <= 0 || validTerminals.Count <= 0)
            {
                passwordHelpText = EOSTerminalUtils.FormatLogPositionHint(Array.Empty<string>());
                return false;
            }

            string[] managedParts = new string[partCount];
            for (int i = 0; i < partCount; i++)
                managedParts[i] = splitPassword[i];

            // Pre-resolve all locations before removing previous logs or writing new ones.
            var partTargets = new List<LG_ComputerTerminal>(partCount);
            var seenPointers = new HashSet<IntPtr>();
            var locations = new List<string>(partCount);
            for (int i = 0; i < partCount; i++)
            {
                var target = validTerminals[i % validTerminals.Count];
                partTargets.Add(target);
                if (seenPointers.Add(target.Pointer))
                {
                    locations.Add(EOSTerminalUtils.GetPasswordLogLocation(target, null));
                }
            }

            // Clean up previously scattered logs for this locked terminal on checkpoint recall
            // and reuse their filenames when possible.
            vanillaScatterWrittenLogs.TryGetValue(lockedTerminal.Pointer, out var previousLogs);
            if (previousLogs != null)
            {
                foreach (var written in previousLogs)
                {
                    if (written?.Terminal != null && !string.IsNullOrEmpty(written.FileName))
                    {
                        written.Terminal.RemoveLocalLog(written.FileName);
                    }
                }
            }

            var newWrittenLogs = new List<EOSTerminalUtils.WrittenPasswordLog>(partCount);
            string termNum = LG_TerminalPasswordLinkerJob.GetTerminalNumber(lockedTerminal);
            var reservedPerTerminal = new Dictionary<IntPtr, HashSet<string>>();

            for (int i = 0; i < partCount; i++)
            {
                var passwordTerminal = partTargets[i];
                string partContent = EOSTerminalUtils.FormatPasswordPart(
                    managedParts,
                    i,
                    partCount,
                    showPasswordPartPositions,
                    emptyPasswordPart ?? string.Empty);

                if (!reservedPerTerminal.TryGetValue(passwordTerminal.Pointer, out var reserved))
                {
                    reserved = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    reservedPerTerminal[passwordTerminal.Pointer] = reserved;
                }

                var localLogs = passwordTerminal.GetLocalLogs();
                string fileName = null;
                if (previousLogs != null
                    && i < previousLogs.Count
                    && previousLogs[i]?.Terminal != null
                    && previousLogs[i].Terminal.Pointer == passwordTerminal.Pointer
                    && !string.IsNullOrEmpty(previousLogs[i].FileName))
                {
                    string candidate = previousLogs[i].FileName;
                    string upper = candidate.ToUpperInvariant();
                    if (!reserved.Contains(upper) && (localLogs == null || !localLogs.ContainsKey(upper)))
                    {
                        fileName = candidate;
                    }
                }

                if (fileName == null)
                {
                    int logNum = (logIds != null && i < logIds.Length) ? logIds[i] : (i + 1);
                    string partTag = showPasswordPartPositions ? $"0{i + 1}" : $"0{logNum}";

                    fileName = EOSTerminalUtils.BuildUniquePasswordLogFileName(
                        termNum,
                        partTag,
                        passwordTerminal.HasPasswordPart,
                        candidate =>
                        {
                            string upper = candidate.ToUpperInvariant();
                            return reserved.Contains(upper) || (localLogs != null && localLogs.ContainsKey(upper));
                        });
                }
                reserved.Add(fileName.ToUpperInvariant());

                TerminalLogFileData passwordLog = new TerminalLogFileData()
                {
                    FileName = fileName,
                    FileContent = new LocalizedText()
                    {
                        UntranslatedText = string.Format(Text.Get(partCount > 1 ? 1431221909 : 2260297836), partContent),
                        Id = 0u
                    }
                };
                passwordTerminal.AddLocalLog(passwordLog);
                newWrittenLogs.Add(new EOSTerminalUtils.WrittenPasswordLog
                {
                    Terminal = passwordTerminal,
                    FileName = fileName
                });

                passwordTerminal.HasPasswordPart = true;
                passwordTerminal.HeldPasswordPart = partContent;
            }

            vanillaScatterWrittenLogs[lockedTerminal.Pointer] = newWrittenLogs;
            passwordHelpText = EOSTerminalUtils.FormatLogPositionHint(locations);
            return false;
        }
    }
}
