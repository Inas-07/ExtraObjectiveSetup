using ChainedPuzzles;
using ExtraObjectiveSetup.Objectives.TerminalUplink;
using ExtraObjectiveSetup.Instances;
using HarmonyLib;
using LevelGeneration;
using SNetwork;
using Localization;

namespace ExtraObjectiveSetup.Patches.Uplink
{
    [HarmonyPatch]
    internal static class TerminalUplinkConnect
    {
        // normal uplink: rewrite the method to do more things
        [HarmonyPrefix]
        [HarmonyPatch(typeof(LG_ComputerTerminalCommandInterpreter), nameof(LG_ComputerTerminalCommandInterpreter.TerminalUplinkConnect))]
        private static bool Pre_LG_ComputerTerminalCommandInterpreter_TerminalUplinkConnect(
            LG_ComputerTerminalCommandInterpreter __instance, string param1, string param2, ref bool __result)
        {
            var uplinkTerminal = __instance.m_terminal;

            if (uplinkTerminal.m_isWardenObjective) return true; // vanilla uplink

            if (LG_ComputerTerminalManager.OngoingUplinkConnectionTerminalId != 0U && LG_ComputerTerminalManager.OngoingUplinkConnectionTerminalId != uplinkTerminal.SyncID)
            {
                __instance.AddOngoingUplinkOutput();
                return false;
            }

            if (!TerminalInstanceManager.Current.TryGetRegisteredKey(uplinkTerminal, out var globalIndex, out var instanceIndex))
            {
                globalIndex = TerminalInstanceManager.Current.GetGlobalZoneIndex(uplinkTerminal);
                instanceIndex = TerminalInstanceManager.Current.GetZoneInstanceIndex(uplinkTerminal);
            }
            var uplinkConfig = UplinkObjectiveManager.Current.GetDefinition(globalIndex, instanceIndex);
            if (uplinkConfig == null) return true;

            if (!uplinkConfig.UseUplinkAddress)
            {
                param1 = __instance.m_terminal.UplinkPuzzle.TerminalUplinkIP;
            }

            if (!uplinkConfig.UseUplinkAddress || string.Equals(param1, __instance.m_terminal.UplinkPuzzle.TerminalUplinkIP, System.StringComparison.OrdinalIgnoreCase))
            {
                __instance.m_terminal.TrySyncSetCommandRule(TERM_Command.TerminalUplinkConnect, TERM_CommandRule.OnlyOnce);
                if (__instance.m_terminal.ChainedPuzzleForWardenObjective != null)
                {
                    __instance.AddOutput("");
                    __instance.AddOutput(Text.Get(3268596368));
                    __instance.AddOutput(Text.Get(3041541194));
                    if (SNet.IsMaster)
                    {
                        __instance.m_terminal.ChainedPuzzleForWardenObjective.AttemptInteract(eChainedPuzzleInteraction.Activate);
                    }
                }
                else
                    __instance.StartTerminalUplinkSequence(param1);
                __result = true;
            }
            else
            {
                __instance.AddUplinkWrongAddressError(param1);
                __result = false;
            }

            return false;
        }

    }
}
