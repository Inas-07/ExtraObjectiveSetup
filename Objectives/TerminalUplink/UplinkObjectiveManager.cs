using GTFO.API;
using ExtraObjectiveSetup.Utils;
using System.Collections.Generic;
using LevelGeneration;
using ChainedPuzzles;
using GameData;
using Localization;
using System;
using GTFO.API.Extensions;
using ExtraObjectiveSetup.Instances;
using ExtraObjectiveSetup.BaseClasses;
using AmorLib.Networking.StateReplicators;
using ExtraObjectiveSetup.Instances.ChainedPuzzle;
using ExtraObjectiveSetup.Tweaks.TerminalTweak;
using SNetwork;
using UnityEngine;

namespace ExtraObjectiveSetup.Objectives.TerminalUplink
{
    internal sealed class UplinkObjectiveManager: InstanceDefinitionManager<UplinkDefinition>
    {
        public static UplinkObjectiveManager Current { get; private set; } = new();

        private TextDataBlock UplinkAddrLogContentBlock = null;

        private Dictionary<IntPtr, StateReplicator<UplinkState>> stateReplicators = new();
        private Dictionary<IntPtr, UplinkDefinition> wardenUplinkDefs { get; } = new();

        private List<UplinkRound> builtRoundPuzzles = new();

        protected override string DEFINITION_NAME { get; } = "TerminalUplink";

        protected override void AddDefinitions(InstanceDefinitionsForLevel<UplinkDefinition> definitions)
        {
            // because we have chained puzzles, sorting is necessary to preserve chained puzzle instance order.
            Sort(definitions);
            definitions.Definitions.ForEach(u => u.RoundOverrides.Sort((r1, r2) => r1.RoundIndex != r2.RoundIndex ? (r1.RoundIndex < r2.RoundIndex ? -1 : 1) : 0));

            base.AddDefinitions(definitions);
        }

        public UplinkDefinition GetWardenDefinition(LG_ComputerTerminal terminal) => wardenUplinkDefs.GetValueOrDefault(terminal.Pointer);

        private void Build(UplinkDefinition def)
        {
            if (def.WardenObjectiveIndex >= 0)
            {
                var wardenTerminal = TerminalInstanceManager.Current.GetWardenUplink(def.LayerType, def.WardenObjectiveIndex);
                if (wardenTerminal == null || !wardenTerminal.m_isWardenObjective || (wardenTerminal.WardenObjectiveType != TERM_WO_Type.Uplink && wardenTerminal.WardenObjectiveType != TERM_WO_Type.CorruptedUplink))
                {
                    EOSLogger.Error($"BuildUplink: warden objective uplink not built, aborting! (Null: {wardenTerminal == null}, IsWarden: {wardenTerminal?.m_isWardenObjective}, ObjectiveType: {wardenTerminal?.WardenObjectiveType})");
                    return;
                }

                wardenUplinkDefs.TryAdd(wardenTerminal.Pointer, def);
                return;
            }

            var uplinkTerminal = TerminalInstanceManager.Current.GetInstance(def.DimensionIndex, def.LayerType, def.LocalIndex, def.InstanceIndex);

            if (uplinkTerminal == null) return;

            if (uplinkTerminal.m_isWardenObjective)
            {
                EOSLogger.Error($"BuildUplink: terminal uplink already built (by vanilla or custom build), aborting!");
                return;
            }

            LG_ComputerTerminal receiver = null;
            if (def.SetupAsCorruptedUplink)
            {
                receiver = TerminalInstanceManager.Current.GetInstance(
                    def.CorruptedUplinkReceiver.DimensionIndex,
                    def.CorruptedUplinkReceiver.LayerType,
                    def.CorruptedUplinkReceiver.LocalIndex,
                    def.CorruptedUplinkReceiver.InstanceIndex);

                if (receiver == null)
                {
                    EOSLogger.Error("BuildUplink: SetupAsCorruptedUplink specified but didn't find the receiver terminal!");
                    return;
                }

                if (receiver.Pointer == uplinkTerminal.Pointer)
                {
                    EOSLogger.Error("BuildUplink: Don't specify uplink sender and receiver on the same terminal");
                    return;
                }
            }

            if (def.ChainedPuzzleToStartUplink != 0)
            {
                if (GameDataBlockBase<ChainedPuzzleDataBlock>.GetBlock(def.ChainedPuzzleToStartUplink) == null)
                {
                    EOSLogger.Error($"BuildUplink: ChainedPuzzleToStartUplink id {def.ChainedPuzzleToStartUplink} not found in ChainedPuzzleDataBlock, aborting uplink build!");
                    return;
                }

                var startArea = uplinkTerminal.SpawnNode?.m_area ?? uplinkTerminal.ConnectedReactor?.SpawnNode?.m_area;
                if (startArea == null || uplinkTerminal.m_wardenObjectiveSecurityScanAlign == null)
                {
                    EOSLogger.Error($"BuildUplink: {uplinkTerminal.PublicName} requires ChainedPuzzleToStartUplink ({def.ChainedPuzzleToStartUplink}) but has no valid SpawnNode area or scan align, aborting uplink build!");
                    return;
                }
            }

            foreach (var roundOverride in def.RoundOverrides)
            {
                if (roundOverride.ChainedPuzzleToEndRound == 0u) continue;
                if (GameDataBlockBase<ChainedPuzzleDataBlock>.GetBlock(roundOverride.ChainedPuzzleToEndRound) == null)
                {
                    EOSLogger.Error($"BuildUplink: ChainedPuzzleToEndRound id {roundOverride.ChainedPuzzleToEndRound} not found in ChainedPuzzleDataBlock, aborting uplink build!");
                    return;
                }

                LG_ComputerTerminal target = roundOverride.BuildChainedPuzzleOn == UplinkTerminal.RECEIVER
                    && def.SetupAsCorruptedUplink
                    && receiver != null
                    ? receiver
                    : uplinkTerminal;
                var roundAreaCheck = target.SpawnNode?.m_area ?? target.ConnectedReactor?.SpawnNode?.m_area;
                if (roundAreaCheck == null || target.m_wardenObjectiveSecurityScanAlign == null)
                {
                    EOSLogger.Error($"BuildUplink: {target.PublicName} requires ChainedPuzzleToEndRound ({roundOverride.ChainedPuzzleToEndRound}) but has no valid SpawnNode area or scan align, aborting uplink build!");
                    return;
                }
            }

            if (receiver != null)
            {
                uplinkTerminal.CorruptedUplinkReceiver = receiver;
                receiver.CorruptedUplinkReceiver = uplinkTerminal; // need to set on both side
            }

            uplinkTerminal.UplinkPuzzle = new TerminalUplinkPuzzle();
            SetupUplinkPuzzle(uplinkTerminal.UplinkPuzzle, uplinkTerminal, def);
            uplinkTerminal.UplinkPuzzle.OnPuzzleSolved += new Action(() =>
            {
                def.EventsOnComplete?.ForEach(e => WardenObjectiveManager.CheckAndExecuteEventsOnTrigger(e, eWardenObjectiveEventTrigger.None, true));
            });

            uplinkTerminal.m_command.AddCommand(
                uplinkTerminal.CorruptedUplinkReceiver == null ? TERM_Command.TerminalUplinkConnect : TERM_Command.TerminalCorruptedUplinkConnect, 
                def.UseUplinkAddress ? "UPLINK_CONNECT" : "UPLINK_ESTABLISH", 
                new LocalizedText() {
                UntranslatedText = Text.Get(3914968919),
                Id = 3914968919
                });

            uplinkTerminal.m_command.AddCommand(TERM_Command.TerminalUplinkVerify, "UPLINK_VERIFY", new LocalizedText()
            {
                UntranslatedText = Text.Get(1728022075),
                Id = 1728022075
            });

            if (def.UseUplinkAddress)
            {
                LG_ComputerTerminal addressLogTerminal = null;

                EOSLogger.Debug($"BuildUplinkOverride: UseUplinkAddress");
                addressLogTerminal = TerminalInstanceManager.Current.GetInstance(def.UplinkAddressLogPosition.DimensionIndex, def.UplinkAddressLogPosition.LayerType, def.UplinkAddressLogPosition.LocalIndex, def.UplinkAddressLogPosition.InstanceIndex);
                if (addressLogTerminal == null)
                {
                    EOSLogger.Error($"BuildUplinkOverride: didn't find the terminal to put the uplink address log, will put on uplink terminal");
                    addressLogTerminal = uplinkTerminal;
                }

                addressLogTerminal.AddLocalLog(new TerminalLogFileData()
                {
                    FileName = $"UPLINK_ADDR_{uplinkTerminal.m_serialNumber}.LOG",
                    FileContent = new LocalizedText() 
                    { 
                        UntranslatedText = string.Format(UplinkAddrLogContentBlock != null ? Text.Get(UplinkAddrLogContentBlock.persistentID) : "Available uplink address for TERMINAL_{0}: {1}", uplinkTerminal.m_serialNumber, uplinkTerminal.UplinkPuzzle.TerminalUplinkIP),
                        Id = 0
                    }
                }, true);

                addressLogTerminal.m_command.ClearOutputQueueAndScreenBuffer();
                addressLogTerminal.m_command.AddInitialTerminalOutput();
            }

            if (def.ChainedPuzzleToStartUplink != 0)
            {
                var block = GameDataBlockBase<ChainedPuzzleDataBlock>.GetBlock(def.ChainedPuzzleToStartUplink);
                if (block == null)
                {
                    EOSLogger.Error($"BuildTerminalUplink: ChainedPuzzleToActive with id {def.ChainedPuzzleToStartUplink} is specified but no ChainedPuzzleDataBlock definition is found... Won't build");
                    uplinkTerminal.m_chainPuzzleForWardenObjective = null;
                }
                else
                {
                    var sourceArea = uplinkTerminal.SpawnNode?.m_area ?? uplinkTerminal.ConnectedReactor?.SpawnNode?.m_area;
                    if (sourceArea == null || uplinkTerminal.m_wardenObjectiveSecurityScanAlign == null)
                    {
                        EOSLogger.Error($"BuildTerminalUplink: {uplinkTerminal.PublicName} has no valid SpawnNode area or scan align, skipping start chained puzzle.");
                        uplinkTerminal.m_chainPuzzleForWardenObjective = null;
                    }
                    else
                    {
                        uplinkTerminal.m_chainPuzzleForWardenObjective = ChainedPuzzleManager.CreatePuzzleInstance(
                            block,
                            sourceArea,
                            uplinkTerminal.m_wardenObjectiveSecurityScanAlign.position,
                            uplinkTerminal.m_wardenObjectiveSecurityScanAlign);

                        if(def.SetupAsCorruptedUplink)
                        {
                            uplinkTerminal.m_chainPuzzleForWardenObjective.Add_OnStateChange((oldState, newState, isRecall) =>
                            {
                                if (oldState.status == newState.status) return;
                                switch (newState.status)
                                {
                                    case eChainedPuzzleStatus.Solved:
                                        if (!isRecall)
                                        {
                                            uplinkTerminal.CorruptedUplinkReceiver.m_command.StartTerminalUplinkSequence(string.Empty, true);
                                            ChangeState(uplinkTerminal, new() { Status = UplinkStatus.InProgress, CurrentRoundIndex = 0 });
                                        }
                                        break;
                                }
                            });
                        }
                        else
                        {
                            uplinkTerminal.m_chainPuzzleForWardenObjective.Add_OnStateChange((oldState, newState, isRecall) =>
                            {
                                if (oldState.status == newState.status) return;
                                switch (newState.status)
                                {
                                    case eChainedPuzzleStatus.Solved:
                                        if (!isRecall)
                                        {
                                            uplinkTerminal.m_command.StartTerminalUplinkSequence(uplinkTerminal.UplinkPuzzle.TerminalUplinkIP);
                                        }
                                        break;
                                }
                            });
                        }
                    }
                }
            }

            foreach(var roundOverride in def.RoundOverrides)
            {
                if(roundOverride.ChainedPuzzleToEndRound != 0u)
                {
                    var block = GameDataBlockBase<ChainedPuzzleDataBlock>.GetBlock(roundOverride.ChainedPuzzleToEndRound);
                    if(block != null)
                    {
                        LG_ComputerTerminal t = null;
                        switch (roundOverride.BuildChainedPuzzleOn)
                        {
                            case UplinkTerminal.SENDER: t = uplinkTerminal; break;
                            case UplinkTerminal.RECEIVER: 
                                if(def.SetupAsCorruptedUplink && uplinkTerminal.CorruptedUplinkReceiver != null)
                                {
                                    t = uplinkTerminal.CorruptedUplinkReceiver;
                                }
                                else
                                {
                                    EOSLogger.Error($"ChainedPuzzleToEndRound: {roundOverride.ChainedPuzzleToEndRound} specified to build on receiver but this is not a properly setup-ed corr-uplink! Will build ChainedPuzzle on sender side");
                                    t = uplinkTerminal;
                                }
                                break;

                            default: EOSLogger.Error($"Unimplemented enum UplinkTerminal type {roundOverride.BuildChainedPuzzleOn}"); continue;
                        }

                        var roundArea = t.SpawnNode?.m_area ?? t.ConnectedReactor?.SpawnNode?.m_area;
                        if (roundArea == null || t.m_wardenObjectiveSecurityScanAlign == null)
                        {
                            EOSLogger.Error($"ChainedPuzzleToEndRound: {t.PublicName} has no valid SpawnNode area or scan align, skipping round chained puzzle.");
                            continue;
                        }

                        roundOverride.ChainedPuzzleToEndRoundInstance = ChainedPuzzleManager.CreatePuzzleInstance(
                            block,
                            roundArea,
                            t.m_wardenObjectiveSecurityScanAlign.position,
                            t.m_wardenObjectiveSecurityScanAlign);

                        builtRoundPuzzles.Add(roundOverride);
                    }
                    else
                    {
                        EOSLogger.Error($"ChainedPuzzleToEndRound: {roundOverride.ChainedPuzzleToEndRound} specified but didn't find its ChainedPuzzleDatablock definition! Will not build!");
                    }
                }
            }

            SetupUplinkReplicator(uplinkTerminal);
            EOSLogger.Debug($"BuildUplink: built on {(def.DimensionIndex, def.LayerType, def.LocalIndex, def.InstanceIndex)}");
        }
        
        private void SetupUplinkPuzzle(TerminalUplinkPuzzle uplinkPuzzle, LG_ComputerTerminal terminal, UplinkDefinition def)
        {
            uplinkPuzzle.m_rounds = new List<TerminalUplinkPuzzleRound>().ToIl2Cpp();
            uplinkPuzzle.TerminalUplinkIP = SerialGeneratorManager.GetIPAddress(def.UseIPv6Addresses);
            uplinkPuzzle.m_roundIndex = 0;
            uplinkPuzzle.m_lastRoundIndexToUpdateGui = -1;
            uplinkPuzzle.m_position = terminal.transform.position;
            uplinkPuzzle.IsCorrupted = def.SetupAsCorruptedUplink && terminal.CorruptedUplinkReceiver != null;
            uplinkPuzzle.m_terminal = terminal;
            uint verificationRound = Math.Max(def.NumberOfVerificationRounds, 1u);
            for (int i = 0; i < verificationRound; ++i)
            {
                int candidateWords = Math.Clamp(def.CandidateWordsCount, 6, 15);
                TerminalUplinkPuzzleRound uplinkPuzzleRound = new TerminalUplinkPuzzleRound()
                {
                    CorrectIndex = Builder.SessionSeedRandom.Range(0, candidateWords, "NO_TAG"),
                    Prefixes = new string[candidateWords],
                    Codes = new string[candidateWords]
                };

                for (int j = 0; j < candidateWords; ++j)
                {
                    uplinkPuzzleRound.Codes[j] = SerialGeneratorManager.GetCodeWord(def.CodeWordLength);
                    uplinkPuzzleRound.Prefixes[j] = SerialGeneratorManager.GetCodeWordPrefix(def.UseHardCodeWordPrefixes, def.HyphenateCodeWordPrefixes);
                }

                uplinkPuzzle.m_rounds.Add(uplinkPuzzleRound);
            }
        }

        private void SetupUplinkReplicator(LG_ComputerTerminal uplinkTerminal)
        {
            uint replicatorID = EOSNetworking.AllotReplicatorID();
            if (replicatorID == EOSNetworking.INVALID_ID)
            {
                EOSLogger.Error($"BuildUplink: Cannot create state replicator!");
                return;
            }

            var replicator = StateReplicator<UplinkState>.Create(replicatorID, new() { Status = UplinkStatus.Unfinished }, LifeTimeType.Session);
            replicator.OnStateChanged += (oldState, newState, isRecall) =>
            {
                if (oldState.Status == newState.Status) return;
                EOSLogger.Log($"Uplink - OnStateChanged: {oldState.Status} -> {newState.Status}");
                switch (newState.Status)
                {
                    case UplinkStatus.Unfinished:
                        uplinkTerminal.UplinkPuzzle.CurrentRound.ShowGui = false;
                        uplinkTerminal.UplinkPuzzle.Connected = false;
                        uplinkTerminal.UplinkPuzzle.Solved = false;
                        uplinkTerminal.UplinkPuzzle.m_roundIndex = 0;
                        if (isRecall)
                        {
                            // the puzzle is regenerated on recall, so the index has to move with it
                            SerialGeneratorManager.RerollCorrectIndex(uplinkTerminal.UplinkPuzzle, CheckpointManager.CheckpointUsage - oldState.RetryCount);
                        }
                        break;
                    case UplinkStatus.InProgress:
                        uplinkTerminal.UplinkPuzzle.CurrentRound.ShowGui = true;
                        uplinkTerminal.UplinkPuzzle.Connected = true;
                        uplinkTerminal.UplinkPuzzle.Solved = false;
                        uplinkTerminal.UplinkPuzzle.m_roundIndex = newState.CurrentRoundIndex;
                        break;
                    case UplinkStatus.Finished:
                        uplinkTerminal.UplinkPuzzle.CurrentRound.ShowGui = false;
                        uplinkTerminal.UplinkPuzzle.Connected = true;
                        uplinkTerminal.UplinkPuzzle.Solved = true;
                        uplinkTerminal.UplinkPuzzle.m_roundIndex = uplinkTerminal.UplinkPuzzle.m_rounds.Count - 1;
                        break;
                }
            };

            stateReplicators[uplinkTerminal.Pointer] = replicator;
            EOSLogger.Debug($"BuildUplink: Replicator created");
        }

        internal void ChangeState(LG_ComputerTerminal terminal, UplinkState newState)
        {
            if (!stateReplicators.ContainsKey(terminal.Pointer))
            {
                EOSLogger.Error($"{terminal.ItemKey} doesn't have a registered StateReplicator!");
                return;
            }

            if(SNet.IsMaster)
            {
                stateReplicators[terminal.Pointer].SetState(newState with { RetryCount = CheckpointManager.CheckpointUsage });
            }
        }

        private void OnBuildDone()
        {
            if (!definitions.ContainsKey(RundownManager.ActiveExpedition.LevelLayoutData)) return;
            if (UplinkAddrLogContentBlock == null)
            {
                UplinkAddrLogContentBlock = GameDataBlockBase<TextDataBlock>.GetBlock("InGame.UplinkTerminal.UplinkAddrLog");
            }
            definitions[RundownManager.ActiveExpedition.LevelLayoutData].Definitions.ForEach(Build);
        }

        private void Clear()
        {
            //if (!definitions.ContainsKey(RundownManager.ActiveExpedition.LevelLayoutData)) return;
            //definitions[RundownManager.ActiveExpedition.LevelLayoutData]
            //    .Definitions
            //    .ForEach((def) => def.RoundOverrides.ForEach(r => r.ChainedPuzzleToEndRoundInstance = null));

            builtRoundPuzzles.ForEach(r => { r.ChainedPuzzleToEndRoundInstance = null; });
            builtRoundPuzzles.Clear();
            wardenUplinkDefs.Clear();
            stateReplicators.Clear();
        }

        static UplinkObjectiveManager()
        {

        }

        private UplinkObjectiveManager() : base() 
        {
            LevelAPI.OnBuildDone += OnBuildDone;
            LevelAPI.OnLevelCleanup += Clear;
            LevelAPI.OnBuildStart += Clear;
        }
    }
}