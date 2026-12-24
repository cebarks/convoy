using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;
#if NET10_0_OR_GREATER
using KeyboardShortcut = BepInEx.Unity.IL2CPP.Configuration.KeyboardShortcut;
#endif

namespace Convoy
{
    public class ConvoyConfig
    {
        private readonly ConfigFile _config;

        public ConfigEntry<KeyboardShortcut>? PanelKeybind { get; private set; }
        public ConfigEntry<bool> VerifyInstalledFilesOnStartup { get; }

        private readonly ConfigEntry<long> _spoolMaxBytes;

        public ConvoyConfig(ConfigFile config)
        {
            _config = config;
            VerifyInstalledFilesOnStartup = config.Bind("Convoy", "Verify installed files on startup", false,
                "Check tracked installed files at startup and offer confirmed repairs. Download integrity and file-replacement safety checks always remain enabled.");
            _spoolMaxBytes = config.Bind("Convoy", "Spool Max Bytes", TransferSpool.DefaultMaxBytes,
                "Maximum bytes for the private transfer cache (rollback is budgeted separately).");
            PanelKeybind = _config.Bind("Convoy", "Panel Keybind",
                new KeyboardShortcut(KeyCode.F9),
                "Keybind to toggle the Convoy panel");
        }

        public long SpoolMaxBytes { get => _spoolMaxBytes.Value; set => _spoolMaxBytes.Value = value; }

        public List<CachedGroup> RegisterOptionalGroups(List<CatalogGroup> groups)
        {
            var cached = new List<CachedGroup>();
            foreach (var group in groups.Where(g => g.Tier == "optional"))
            {
                var modList = string.Join(", ", group.Mods.Select(m => $"{m.Name} v{m.Version}"));
                cached.Add(new CachedGroup { Slug = group.Slug, Name = group.Name, Description = modList });
            }
            return cached;
        }
    }
}
