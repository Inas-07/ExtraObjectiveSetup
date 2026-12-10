using LevelGeneration;
using GameData;
using Localization;
using System.Collections.Generic;
using ExtraObjectiveSetup.BaseClasses.CustomTerminalDefinition;
using System;

namespace ExtraObjectiveSetup.Utils
{
    public static partial class EOSTerminalUtils
    {
        internal sealed class PasswordPartTarget
        {
            public LG_ComputerTerminal Terminal { get; init; }
            public CustomTerminalZoneSelectionData Selection { get; init; }
        }

        internal sealed class WrittenPasswordLog
        {
            public LG_ComputerTerminal Terminal { get; init; }
            public string FileName { get; init; }
        }

        internal sealed class PasswordBuildRecord
        {
            public TerminalPasswordData Data { get; init; }
            public bool BuildFailed { get; init; }
            public int LastAppliedCheckpointUsage { get; set; }
            public List<PasswordPartTarget> SelectedParts { get; } = new();
            public List<WrittenPasswordLog> WrittenLogs { get; } = new();
        }

        public static LG_ComputerTerminal SelectPasswordTerminal(eDimensionIndex dimensionIndex, LG_LayerType layerType, eLocalZoneIndex localIndex, eSeedType seedType, int staticSeed = 1)
        {
            return SelectPasswordTerminalInternal(dimensionIndex, layerType, localIndex, seedType, staticSeed, null, null);
        }

        internal static LG_ComputerTerminal SelectPasswordTerminalInternal(
            eDimensionIndex dimensionIndex,
            LG_LayerType layerType,
            eLocalZoneIndex localIndex,
            eSeedType seedType,
            int staticSeed,
            LG_ComputerTerminal excludedTerminal,
            HashSet<IntPtr> alreadyPickedInBuild)
        {
            if (seedType == eSeedType.None)
            {
                EOSLogger.Error($"SelectTerminal: unsupported seed type {seedType}");
                return null;
            }

            bool IsNotExcluded(LG_ComputerTerminal x) =>
                x != null && (excludedTerminal == null || x.Pointer != excludedTerminal.Pointer);

            var candidateTerminals = FindTerminal(dimensionIndex, layerType, localIndex, x =>
                IsNotExcluded(x)
                && !x.HasPasswordPart
                && (alreadyPickedInBuild == null || !alreadyPickedInBuild.Contains(x.Pointer)));

            if (candidateTerminals == null)
            {
                EOSLogger.Error($"SelectTerminal: Could not find zone {(dimensionIndex, layerType, localIndex)}!");
                return null;
            }

            if (candidateTerminals.Count <= 0)
            {
                var fallbackTerminals = FindTerminal(dimensionIndex, layerType, localIndex, IsNotExcluded);
                if (fallbackTerminals == null || fallbackTerminals.Count <= 0)
                {
                    EOSLogger.Error($"SelectTerminal: Could not find any eligible backup terminal in zone {(dimensionIndex, layerType, localIndex)} (excluding locked terminal).");
                    return null;
                }

                EOSLogger.Error($"SelectTerminal: Could not find any terminals without a password part in zone {(dimensionIndex, layerType, localIndex)}, putting the password on already used terminal.");
                return PickTerminalBySeed(fallbackTerminals, seedType, staticSeed);
            }

            return PickTerminalBySeed(candidateTerminals, seedType, staticSeed);
        }

        private static LG_ComputerTerminal PickTerminalBySeed(List<LG_ComputerTerminal> candidates, eSeedType seedType, int staticSeed)
        {
            if (candidates == null || candidates.Count <= 0) return null;

            switch (seedType)
            {
                case eSeedType.SessionSeed:
                    return candidates[Builder.SessionSeedRandom.Range(0, candidates.Count, "NO_TAG")];
                case eSeedType.BuildSeed:
                    return candidates[Builder.BuildSeedRandom.Range(0, candidates.Count, "NO_TAG")];
                case eSeedType.StaticSeed:
                    var previousState = UnityEngine.Random.state;
                    try
                    {
                        UnityEngine.Random.InitState(staticSeed);
                        return candidates[UnityEngine.Random.Range(0, candidates.Count)];
                    }
                    finally
                    {
                        UnityEngine.Random.state = previousState;
                    }
                default:
                    EOSLogger.Error("SelectTerminal: did not have a valid SeedType!!");
                    return null;
            }
        }

        public static void BuildPassword(LG_ComputerTerminal terminal, TerminalPasswordData data)
        {
            TryBuildPassword(terminal, data, out _);
        }

        internal static bool TryBuildPassword(LG_ComputerTerminal terminal, TerminalPasswordData data, out PasswordBuildRecord record)
        {
            record = null;
            if (terminal == null || data == null)
            {
                EOSLogger.Error("EOSTerminalUtils.BuildPassword: terminal or data is null!");
                return false;
            }

            if (!data.PasswordProtected) return true;

            if (terminal.IsPasswordProtected)
            {
                EOSLogger.Error($"EOSTerminalUtils.BuildPassword: {terminal.PublicName} is already password-protected!");
                return false;
            }

            if (!data.GeneratePassword)
            {
                terminal.LockWithPassword(data.Password, data.PasswordHintText);
                return true;
            }

            if (data.TerminalZoneSelectionDatas == null || data.TerminalZoneSelectionDatas.Count <= 0)
            {
                EOSLogger.Error($"Tried to generate a password for terminal {terminal.PublicName} with no {typeof(TerminalZoneSelectionData).Name}!! This is not allowed.");
                return false;
            }

            int checkpointUsage = CheckpointManager.CheckpointUsage;
            string codeWord = Tweaks.TerminalTweak.SerialGeneratorManager.GetDeterministicCodeWord(
                data.PasswordWordLength,
                ComputePasswordSeed(terminal.m_serialNumber, checkpointUsage));
            int passwordPartCount = ResolvePasswordPartCount(codeWord, data.PasswordPartCount);

            // Phase 1: Select and validate all backup terminals before mutating logs or locking the terminal.
            var selectedParts = new List<PasswordPartTarget>(passwordPartCount);
            var newlyPickedPointers = new HashSet<IntPtr>();

            for (int i = 0; i < passwordPartCount; ++i)
            {
                int j = i % data.TerminalZoneSelectionDatas.Count;
                var selectedRange = data.TerminalZoneSelectionDatas[j];
                if (selectedRange == null || selectedRange.Count <= 0)
                {
                    EOSLogger.Error($"BuildPassword: CRITICAL ERROR, empty zone selection range at index {j} for password part ({i + 1}/{passwordPartCount}) on {terminal.PublicName}.");
                    return false;
                }

                int selectedIdx = Builder.SessionSeedRandom.Range(0, selectedRange.Count, "NO_TAG");
                var selectedData = selectedRange[selectedIdx];
                if (selectedData == null)
                {
                    EOSLogger.Error($"BuildPassword: CRITICAL ERROR, null zone selection data for password part ({i + 1}/{passwordPartCount}) on {terminal.PublicName}.");
                    return false;
                }

                LG_ComputerTerminal passwordTerminal = ResolvePasswordPartTerminal(terminal, selectedData, newlyPickedPointers);
                if (passwordTerminal == null)
                {
                    EOSLogger.Error($"BuildPassword: CRITICAL ERROR, could not get a LG_ComputerTerminal for password part ({i + 1}/{passwordPartCount}) for {terminal.PublicName} backup log. Aborting lock to prevent soft-lock.");
                    return false;
                }

                selectedParts.Add(new PasswordPartTarget
                {
                    Terminal = passwordTerminal,
                    Selection = selectedData
                });
                newlyPickedPointers.Add(passwordTerminal.Pointer);
            }

            record = new PasswordBuildRecord
            {
                Data = data,
                LastAppliedCheckpointUsage = checkpointUsage
            };
            record.SelectedParts.AddRange(selectedParts);

            // Phase 2: Pre-resolve hint locations, write all password logs, and lock the terminal.
            ApplyPasswordAndScatterLogs(terminal, codeWord, record, reusePreviousFileNames: false, lockTerminal: true);
            return true;
        }

        internal static bool RebuildPasswordOnSameTerminals(LG_ComputerTerminal terminal, PasswordBuildRecord record, int checkpointUsage, bool lockTerminal = true)
        {
            if (terminal == null || record == null || record.Data == null || record.BuildFailed)
                return false;

            if (!record.Data.GeneratePassword)
            {
                if (lockTerminal)
                {
                    if (terminal.IsPasswordProtected)
                    {
                        terminal.ResetLockWithPassword();
                    }
                    terminal.LockWithPassword(record.Data.Password, record.Data.PasswordHintText);
                }
                record.LastAppliedCheckpointUsage = checkpointUsage;
                return true;
            }

            // Atomic validation: verify every recorded backup terminal, generate the new codeword,
            // and pre-resolve every location string BEFORE deleting any existing log or resetting the lock.
            if (record.SelectedParts.Count <= 0)
            {
                EOSLogger.Error($"RebuildPasswordOnSameTerminals: no backup terminals recorded for {terminal.PublicName}.");
                return false;
            }

            for (int i = 0; i < record.SelectedParts.Count; i++)
            {
                var part = record.SelectedParts[i];
                if (part?.Terminal == null)
                {
                    EOSLogger.Error($"RebuildPasswordOnSameTerminals: missing backup terminal at part {i} during recall for {terminal.PublicName}. Preserving previous password state.");
                    return false;
                }
            }

            string codeWord = Tweaks.TerminalTweak.SerialGeneratorManager.GetDeterministicCodeWord(
                record.Data.PasswordWordLength,
                ComputePasswordSeed(terminal.m_serialNumber, checkpointUsage));
            if (string.IsNullOrEmpty(codeWord))
            {
                EOSLogger.Error($"RebuildPasswordOnSameTerminals: failed to generate codeword for {terminal.PublicName}. Preserving previous password state.");
                return false;
            }

            // Pre-compute replacement locations & filenames BEFORE touching existing logs.
            int passwordPartCount = ResolvePasswordPartCount(codeWord, record.SelectedParts.Count);
            string[] chunks = SplitCodeWord(codeWord, passwordPartCount);
            var locationEntries = ResolveUniqueLogLocations(record.SelectedParts, passwordPartCount);
            string logPositionText = FormatLogPositionHint(locationEntries);

            // Snapshot previous filenames before clearing so recall can reuse them cleanly without
            // leaking stale entries into m_logVisibleMap.
            var previousLogs = new List<WrittenPasswordLog>(record.WrittenLogs);
            foreach (var written in previousLogs)
            {
                if (written?.Terminal != null && !string.IsNullOrEmpty(written.FileName))
                {
                    written.Terminal.RemoveLocalLog(written.FileName);
                }
            }
            record.WrittenLogs.Clear();

            if (lockTerminal && terminal.IsPasswordProtected)
            {
                terminal.ResetLockWithPassword();
            }

            ApplyPreparedPasswordAndLogs(terminal, codeWord, chunks, passwordPartCount, logPositionText, record, reusePreviousFileNames: true, lockTerminal: lockTerminal, previousLogs: previousLogs);
            record.LastAppliedCheckpointUsage = checkpointUsage;
            return true;
        }

        internal static int ComputePasswordSeed(int terminalSerialNumber, int checkpointUsage)
        {
            unchecked
            {
                int seed = 17;
                seed = seed * 31 + terminalSerialNumber;
                seed = seed * 31 + checkpointUsage;
                return seed;
            }
        }

        private static LG_ComputerTerminal ResolvePasswordPartTerminal(
            LG_ComputerTerminal lockedTerminal,
            CustomTerminalZoneSelectionData selectedData,
            HashSet<IntPtr> alreadyPickedInBuild)
        {
            if (selectedData.SeedType == eSeedType.None)
            {
                if (Builder.CurrentFloor == null
                    || !Builder.CurrentFloor.TryGetZoneByLocalIndex(selectedData.DimensionIndex, selectedData.LayerType, selectedData.LocalIndex, out var passwordZone)
                    || passwordZone == null)
                {
                    EOSLogger.Error($"BuildPassword: seedType {eSeedType.None} specified but cannot find zone {selectedData.GlobalZoneIndexTuple()}");
                    return null;
                }

                if (passwordZone.TerminalsSpawnedInZone == null || passwordZone.TerminalsSpawnedInZone.Count <= 0)
                {
                    EOSLogger.Error($"BuildPassword: seedType {eSeedType.None} specified but cannot find terminal in zone {selectedData.GlobalZoneIndexTuple()}");
                    return null;
                }

                if (selectedData.TerminalIndex < 0 || selectedData.TerminalIndex >= passwordZone.TerminalsSpawnedInZone.Count)
                {
                    EOSLogger.Error($"BuildPassword: TerminalIndex {selectedData.TerminalIndex} out of range (count={passwordZone.TerminalsSpawnedInZone.Count}) in zone {selectedData.GlobalZoneIndexTuple()}");
                    return null;
                }

                var candidate = passwordZone.TerminalsSpawnedInZone[selectedData.TerminalIndex];
                if (candidate == null || candidate.Pointer == lockedTerminal.Pointer)
                {
                    EOSLogger.Error($"BuildPassword: selected backup terminal in zone {selectedData.GlobalZoneIndexTuple()} is null or the locked terminal itself ({lockedTerminal.PublicName}).");
                    return null;
                }

                return candidate;
            }

            return SelectPasswordTerminalInternal(
                selectedData.DimensionIndex,
                selectedData.LayerType,
                selectedData.LocalIndex,
                selectedData.SeedType,
                selectedData.StaticSeed,
                lockedTerminal,
                alreadyPickedInBuild);
        }

        private static List<string> ResolveUniqueLogLocations(List<PasswordPartTarget> selectedParts, int passwordPartCount)
        {
            var seenTerminalPointers = new HashSet<IntPtr>();
            var locationEntries = new List<string>(passwordPartCount);
            for (int i = 0; i < passwordPartCount; ++i)
            {
                var part = selectedParts[i];
                if (seenTerminalPointers.Add(part.Terminal.Pointer))
                {
                    locationEntries.Add(GetPasswordLogLocation(part.Terminal, part.Selection));
                }
            }

            return locationEntries;
        }

        private static void ApplyPasswordAndScatterLogs(
            LG_ComputerTerminal terminal,
            string codeWord,
            PasswordBuildRecord record,
            bool reusePreviousFileNames,
            bool lockTerminal,
            List<WrittenPasswordLog> previousLogs = null)
        {
            int passwordPartCount = ResolvePasswordPartCount(codeWord, record.SelectedParts.Count);
            string[] strArray = SplitCodeWord(codeWord, passwordPartCount);
            var locationEntries = ResolveUniqueLogLocations(record.SelectedParts, passwordPartCount);
            string logPositionText = FormatLogPositionHint(locationEntries);

            ApplyPreparedPasswordAndLogs(terminal, codeWord, strArray, passwordPartCount, logPositionText, record, reusePreviousFileNames, lockTerminal, previousLogs);
        }

        private static void ApplyPreparedPasswordAndLogs(
            LG_ComputerTerminal terminal,
            string codeWord,
            string[] strArray,
            int passwordPartCount,
            string logPositionText,
            PasswordBuildRecord record,
            bool reusePreviousFileNames,
            bool lockTerminal,
            List<WrittenPasswordLog> previousLogs = null)
        {
            var data = record.Data;
            string mask = "";
            if (data.ShowPasswordPartPositions)
            {
                mask = new string('-', strArray[0].Length);
            }

            string termNum = LG_TerminalPasswordLinkerJob.GetTerminalNumber(terminal);
            var reservedLogNamesPerTerminal = new Dictionary<IntPtr, HashSet<string>>();

            for (int i = 0; i < passwordPartCount; ++i)
            {
                var part = record.SelectedParts[i];
                var passwordTerminal = part.Terminal;

                string partContent = FormatPasswordPart(strArray, i, passwordPartCount, data.ShowPasswordPartPositions, mask);

                if (!reservedLogNamesPerTerminal.TryGetValue(passwordTerminal.Pointer, out var reservedNames))
                {
                    reservedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    reservedLogNamesPerTerminal[passwordTerminal.Pointer] = reservedNames;
                }

                var localLogs = passwordTerminal.GetLocalLogs();
                string fileName = null;
                if (reusePreviousFileNames
                    && previousLogs != null
                    && i < previousLogs.Count
                    && previousLogs[i]?.Terminal != null
                    && previousLogs[i].Terminal.Pointer == passwordTerminal.Pointer
                    && !string.IsNullOrEmpty(previousLogs[i].FileName))
                {
                    string candidate = previousLogs[i].FileName;
                    string upper = candidate.ToUpperInvariant();
                    if (!reservedNames.Contains(upper) && (localLogs == null || !localLogs.ContainsKey(upper)))
                    {
                        fileName = candidate;
                    }
                }

                if (fileName == null)
                {
                    string partTag = data.ShowPasswordPartPositions
                        ? $"0{i + 1}"
                        : $"0{Builder.SessionSeedRandom.Range(0, 9, "NO_TAG")}";

                    fileName = BuildUniquePasswordLogFileName(
                        termNum,
                        partTag,
                        passwordTerminal.HasPasswordPart,
                        candidate =>
                        {
                            string upper = candidate.ToUpperInvariant();
                            return reservedNames.Contains(upper) || (localLogs != null && localLogs.ContainsKey(upper));
                        });
                }
                reservedNames.Add(fileName.ToUpperInvariant());

                TerminalLogFileData passwordLog = new TerminalLogFileData()
                {
                    FileName = fileName,
                    FileContent = new LocalizedText()
                    {
                        UntranslatedText = string.Format(Text.Get(passwordPartCount > 1 ? 1431221909 : 2260297836), partContent),
                        Id = 0u
                    }
                };
                passwordTerminal.AddLocalLog(passwordLog);
                record.WrittenLogs.Add(new WrittenPasswordLog
                {
                    Terminal = passwordTerminal,
                    FileName = fileName
                });

                passwordTerminal.HasPasswordPart = true;
                passwordTerminal.HeldPasswordPart = partContent;
            }

            if (lockTerminal)
            {
                string hintText = data.PasswordHintText;
                if (data.ShowPasswordLength)
                {
                    terminal.LockWithPassword(codeWord, hintText, logPositionText, "Char[" + codeWord.Length + "]");
                }
                else
                {
                    terminal.LockWithPassword(codeWord, hintText, logPositionText);
                }
            }
        }

        internal static int ResolvePasswordPartCount(string codeWord, int requestedParts)
        {
            int passwordPartCount = Math.Max(1, requestedParts);
            if (string.IsNullOrEmpty(codeWord)) return 1;

            if (codeWord.Length % passwordPartCount != 0)
            {
                EOSLogger.Error($"Build() password.Length ({codeWord.Length}) not divisible by passwordParts ({passwordPartCount}). Defaulting to 1.");
                return 1;
            }

            return passwordPartCount;
        }

        internal static string[] SplitCodeWord(string codeWord, int passwordPartCount)
        {
            if (passwordPartCount <= 1)
            {
                return new string[1] { codeWord };
            }

            return codeWord.SplitIntoChunksArray(codeWord.Length / passwordPartCount);
        }

        internal static string FormatPasswordPart(string[] chunks, int partIndex, int partCount, bool showPositions, string mask)
        {
            if (!showPositions) return chunks[partIndex];

            string prefix = "";
            for (int index3 = 0; index3 < partIndex; ++index3)
                prefix += mask;

            string result = prefix + chunks[partIndex];
            for (int index4 = partIndex; index4 < partCount - 1; ++index4)
                result += mask;

            return result;
        }

        internal static string BuildUniquePasswordLogFileName(
            string terminalNumber,
            string partTag,
            bool terminalAlreadyHasPasswordPart,
            Func<string, bool> isTaken)
        {
            string baseName = $"key{partTag}_{terminalNumber}";
            string initial = terminalAlreadyHasPasswordPart ? $"{baseName}_1.LOG" : $"{baseName}.LOG";
            if (isTaken == null || !isTaken(initial))
            {
                return initial;
            }

            int suffix = terminalAlreadyHasPasswordPart ? 2 : 1;
            while (true)
            {
                string candidate = $"{baseName}_{suffix}.LOG";
                if (!isTaken(candidate))
                {
                    return candidate;
                }
                suffix++;
            }
        }

        internal static string FormatLogPositionHint(IEnumerable<string> locations)
        {
            return "<b>[Forgot your password?]</b> Backup security key(s) located in logs on " + string.Join(", ", locations) + ".";
        }

        internal static bool TryGetTerminalZone(LG_ComputerTerminal terminal, out LG_Zone zone, CustomTerminalZoneSelectionData selection = null)
        {
            zone = null;
            if (terminal == null) return false;

            zone = terminal.SpawnNode?.m_zone;
            if (zone != null) return true;

            zone = terminal.ConnectedReactor?.SpawnNode?.m_zone;
            if (zone != null) return true;

            if (selection != null && Builder.CurrentFloor != null)
            {
                if (Builder.CurrentFloor.TryGetZoneByLocalIndex(selection.DimensionIndex, selection.LayerType, selection.LocalIndex, out zone) && zone != null)
                {
                    return true;
                }
            }

            if (Builder.CurrentFloor?.allZones != null)
            {
                IntPtr targetPtr = terminal.Pointer;
                foreach (var candidateZone in Builder.CurrentFloor.allZones)
                {
                    if (candidateZone == null || candidateZone.TerminalsSpawnedInZone == null) continue;
                    foreach (var t in candidateZone.TerminalsSpawnedInZone)
                    {
                        if (t != null && t.Pointer == targetPtr)
                        {
                            zone = candidateZone;
                            return true;
                        }
                    }
                }
            }

            zone = null;
            return false;
        }

        internal static string GetPasswordLogLocation(LG_ComputerTerminal terminal, CustomTerminalZoneSelectionData selection)
        {
            if (terminal == null) return string.Empty;

            if (TryGetTerminalZone(terminal, out var zone, selection) && zone != null && zone.NavInfo != null)
            {
                return terminal.PublicName + " in " + zone.AliasName;
            }

            return terminal.PublicName;
        }
    }
}
