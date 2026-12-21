using System.Collections.Generic;
using System.Linq;
using BepInEx.Configuration;
using UnityEngine;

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

        /// <summary>
        /// Per-path F12 opt-out for optional-tier server configs. Enforced paths never
        /// consult this: the enforced tier is a guarantee, not a suggestion.
        /// </summary>
        public bool IsConfigOptedOut(string path) =>
            _config.Bind("Configs", path + " Sync", true,
                "Install and update this server-provided config. Unticking removes the Convoy copy " +
                "and stops syncing; files you edited yourself are never silently touched.").Value == false;
    }
}
