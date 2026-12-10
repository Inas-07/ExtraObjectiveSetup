using HarmonyLib;
using Enemies;
using LevelGeneration;
using SNetwork;
using ExtraObjectiveSetup.Utils;
using ExtraObjectiveSetup.Tweaks.BossEvents;

namespace ExtraObjectiveSetup.Patches
{
    [HarmonyPatch]
    internal class Patch_EventsOnBossDeath
    {
        // called on both host and client side; master arbitrates limited counts and broadcasts approved triggers
        [HarmonyPostfix]
        [HarmonyPatch(typeof(EnemySync), nameof(EnemySync.OnSpawn))]
        private static void Post_SpawnEnemy(EnemySync __instance, pEnemySpawnData spawnData) // 原生怪的mode == hibernate
        {
            if (!SNet.IsMaster) return;

            if (!spawnData.courseNode.TryGet(out var node) || node == null || node.m_zone == null || node.m_zone.Layer == null)
            {
                EOSLogger.Error("Failed to get spawnnode for a boss! Skipped EventsOnBossDeath for it");
                return;
            }

            LG_Zone spawnedZone = node.m_zone;
            var def = BossDeathEventManager.Current.GetDefinition(spawnedZone.DimensionIndex, spawnedZone.Layer.m_type, spawnedZone.LocalIndex);
            if (def == null) return;

            EnemyAgent enemy = __instance.m_agent;

            if (!def.BossIDs.Contains(enemy.EnemyData.persistentID)) return;

            bool isHibernateOrScout = spawnData.mode == Agents.AgentMode.Hibernate || spawnData.mode == Agents.AgentMode.Scout;
            if (!(
                isHibernateOrScout && def.ApplyToHibernate
                || spawnData.mode == Agents.AgentMode.Agressive && def.ApplyToWave
                )) return;

            var mode = isHibernateOrScout ? BossDeathEventManager.Mode.HIBERNATE : BossDeathEventManager.Mode.WAVE;
            bool executedForThisSpawn = false;

            enemy.add_OnDeadCallback(new System.Action(() =>
            {
                if (!SNet.IsMaster || GameStateManager.CurrentStateName != eGameStateName.InLevel) return;
                if (executedForThisSpawn) return;
                executedForThisSpawn = true;

                BossDeathEventManager.Current.HandleBossDeathOnMaster(def, mode);
            }));

            EOSLogger.Debug($"EventsOnBossDeath: added for enemy with id  {enemy.EnemyData.persistentID}, mode: {spawnData.mode}");
        }
    }
}
