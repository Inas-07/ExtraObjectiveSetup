using ExtraObjectiveSetup.BaseClasses;
using ExtraObjectiveSetup.ExtendedWardenEvents;
using ExtraObjectiveSetup.Utils;
using GameData;
using GTFO.API;
using System.Collections.Generic;
using System.Linq;


namespace ExtraObjectiveSetup.Objectives.ObjectiveCounter
{
    public class ObjectiveCounterManager : GenericExpeditionDefinitionManager<ObjectiveCounterDefinition>
    {
        public static ObjectiveCounterManager Current { get; } = new();

        private Dictionary<string, Counter> Counters { get; } = new();

        public IReadOnlyDictionary<string, Counter> AllCounters => Counters;

        protected override string DEFINITION_NAME => "ObjectiveCounter";

        private void Build(ObjectiveCounterDefinition def)
        {
            if(Counters.ContainsKey(def.WorldEventObjectFilter))
            {
                EOSLogger.Error($"Build Counter: counter '{def.WorldEventObjectFilter}' already exists...");
                return;
            }

            var counter = new Counter(def);
            Counters[def.WorldEventObjectFilter] = counter;
            EOSLogger.Debug($"Build Counter: counter '{def.WorldEventObjectFilter}' setup completed");
        }

        public void ChangeCounter(string worldEventObjectFilter, int by)
        {
            if(!Counters.ContainsKey(worldEventObjectFilter))
            {
                EOSLogger.Error($"ChangeCounter: {worldEventObjectFilter} is not defined");
                return;
            }

            if (by == 0) return;

            var counter = Counters[worldEventObjectFilter];
            if(by > 0)
            {
                counter.Increment(by);
            }
            else
            {
                counter.Decrement(-(long)by);
            }
        }

        private void ChangeCounter(WardenObjectiveEventData e)
        {
            string worldEventObjectFilter = e.WorldEventObjectFilter;
            int by = e.Count;
            ChangeCounter(worldEventObjectFilter, by);
        }

        private void SetCounter(string worldEventObjectFilter, int to)
        {
			if (!Counters.ContainsKey(worldEventObjectFilter))
			{
				EOSLogger.Error($"SetCounter: {worldEventObjectFilter} is not defined");
				return;
			}

            var counter = Counters[worldEventObjectFilter];
            counter.Set(to);
		}

        private void SetCounter(WardenObjectiveEventData e)
        {
			string worldEventObjectFilter = e.WorldEventObjectFilter;
			int to = e.Count;
			SetCounter(worldEventObjectFilter, to);
		}

        private void JumpCounter(string worldEventObjectFilter, int by)
        {
            if (!Counters.ContainsKey(worldEventObjectFilter))
            {
                EOSLogger.Error($"JumpCounter: {worldEventObjectFilter} is not defined");
                return;
            }

            if (by == 0) return;

            Counters[worldEventObjectFilter].Jump(by);
        }

        private void JumpCounter(WardenObjectiveEventData e)
        {
            JumpCounter(e.WorldEventObjectFilter, e.Count);
        }

        private void BuildCounters()
        {
            if (!definitions.ContainsKey(CurrentMainLevelLayout)) return;
            definitions[CurrentMainLevelLayout].Definitions.ForEach(Build);
        }

        private void Clear()
        {
            Counters.Values.ToList().ForEach(counter => counter.Replicator?.Unload());
            Counters.Clear();
        }

        private ObjectiveCounterManager() 
        {
            LevelAPI.OnBuildStart += Clear;
            LevelAPI.OnLevelCleanup += Clear;
            LevelAPI.OnBuildDone += BuildCounters;
            EOSWardenEventManager.Current.AddEventDefinition(CounterWardenEvent.ChangeCounter.ToString(), (uint)CounterWardenEvent.ChangeCounter, ChangeCounter);
			EOSWardenEventManager.Current.AddEventDefinition(CounterWardenEvent.SetCounter.ToString(), (uint)CounterWardenEvent.SetCounter, SetCounter);
            EOSWardenEventManager.Current.AddEventDefinition(CounterWardenEvent.JumpCounter.ToString(), (uint)CounterWardenEvent.JumpCounter, JumpCounter);

		}

        static ObjectiveCounterManager() { }
    }
}
