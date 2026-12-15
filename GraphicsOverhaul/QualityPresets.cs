using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using BepInEx.Logging;

namespace GraphicsOverhaul
{
    /// <summary>
    /// The quality presets (D66): Low for older cards (a GTX 1050 Ti), Medium for cards like an RTX 3060 Ti (the default),
    /// High for the fastest cards, Ultra with everything at its maximum. Custom: the settings no longer match a preset.
    /// </summary>
    public enum QualityPreset
    {
        Low,
        Medium,
        High,
        Ultra,
        Custom,
    }

    /// <summary>
    /// Granular quality settings under one preset (D66). Each costly part of the mod registers its own setting with its value
    /// for each preset, and whether it is one of the settings that cost the most frame time (marked "heavy", from
    /// measurements). Choosing a preset sets every registered setting; changing one of them to a value that doesn't match the
    /// preset makes it Custom. At start, settings that match a preset select it (a 0.1 player's Low clouds become the Low
    /// preset), and settings that match none make it Custom: a hand-edited .cfg is never overwritten.
    /// </summary>
    internal sealed class QualityPresets
    {
        private sealed class Item
        {
            public ConfigEntryBase Entry;
            public object[] Values;   // Low, Medium, High, Ultra
            public bool Heavy;
        }

        private static readonly QualityPreset[] Named = { QualityPreset.Low, QualityPreset.Medium, QualityPreset.High, QualityPreset.Ultra };

        private readonly ManualLogSource _log;
        private readonly List<Item> _items = new List<Item>();
        private bool _applying;

        public ConfigEntry<QualityPreset> Preset { get; }

        public QualityPresets(ConfigFile config, ManualLogSource log)
        {
            _log = log;
            Preset = config.Bind("Quality", "Preset", QualityPreset.Medium,
                "Sets every quality setting at once. Low: older graphics cards (a GTX 1050 Ti). Medium: cards like an RTX 3060 Ti. " +
                "High: the fastest cards. Ultra: everything at its maximum. Custom: you changed a setting yourself; pick a preset to go back.");
            Preset.SettingChanged += (_, __) => ApplyPreset();
        }

        /// <summary>A quality setting, with its value at Low, Medium, High and Ultra. Its default should be the Medium value.</summary>
        public void Add<T>(ConfigEntry<T> entry, bool heavy, T low, T medium, T high, T ultra)
        {
            _items.Add(new Item { Entry = entry, Values = new object[] { low, medium, high, ultra }, Heavy = heavy });
            entry.SettingChanged += (_, __) => OnSettingChanged();
        }

        /// <summary>Whether a registered setting is one of the heaviest (its label carries the mark).</summary>
        public bool IsHeavy(ConfigEntryBase entry) => _items.Any(i => i.Entry == entry && i.Heavy);

        /// <summary>The label for a setting's row: " (heavy)" added to the heaviest ones.</summary>
        public string Label(ConfigEntryBase entry, string label) => IsHeavy(entry) ? label + " (heavy)" : label;

        /// <summary>After every setting is added: select the preset the settings match, or Custom.</summary>
        public void Reconcile()
        {
            var p = Preset.Value;
            if (p != QualityPreset.Custom && Matches(p)) return;
            var found = Named.Where(Matches).Select(n => (QualityPreset?)n).FirstOrDefault() ?? QualityPreset.Custom;
            if (found == p) return;
            _log.LogInfo($"Quality: the settings match {(found == QualityPreset.Custom ? "no preset" : "the " + found + " preset")}, so the preset is {found} (was {p})");
            Set(found);
        }

        private bool Matches(QualityPreset p) => _items.All(i => Equals(i.Entry.BoxedValue, i.Values[(int)p]));

        private void ApplyPreset()
        {
            var p = Preset.Value;
            if (_applying || p == QualityPreset.Custom) return;
            _applying = true;
            try
            {
                foreach (var i in _items)
                    if (!Equals(i.Entry.BoxedValue, i.Values[(int)p])) i.Entry.BoxedValue = i.Values[(int)p];
            }
            finally { _applying = false; }
        }

        private void OnSettingChanged()
        {
            if (_applying) return;
            var p = Preset.Value;
            if (p != QualityPreset.Custom && !Matches(p)) Set(QualityPreset.Custom);
        }

        private void Set(QualityPreset p)
        {
            _applying = true;
            try { Preset.Value = p; }
            finally { _applying = false; }
        }
    }
}
