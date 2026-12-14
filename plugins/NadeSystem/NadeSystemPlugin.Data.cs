using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Capabilities;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Cvars;
using CounterStrikeSharp.API.Modules.Events;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.UserMessages;
using CounterStrikeSharp.API.Modules.Utils;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace NadeSystem;

public partial class NadeSystemPlugin : BasePlugin
{
    // ═══════════════════════════════════════════════════════════
    //  DB I/O
    //  Reads every *.json in the grenades/ folder.
    //  Each file is a JSON array produced by convert_lineups.py.
    //  Expected filename convention: <mapname>_<grenadeType>.json
    //  but the mapName field inside each entry is authoritative.
    // ═══════════════════════════════════════════════════════════

    // * Loads and normalizes grenade records for the active map
    private void LoadDb()
    {
        int loaded = 0;
        foreach (var file in Directory.GetFiles(DataDir, "*.json"))
        {
            try
            {
                var text = File.ReadAllText(file);
                var list = JsonSerializer.Deserialize<List<GrenadeData>>(text);
                if (list == null) continue;
                foreach (var entry in list)
                {
                    entry.Description ??= "";
                    // Normalize once at load so hot paths can compare without ToLower()
                    entry.GrenadeType = (entry.GrenadeType ?? "").ToLowerInvariant();
                    // Rewrite grenadeType to "decoy" if description contains "decoy"
                    if (entry.Description.Contains("decoy", StringComparison.OrdinalIgnoreCase))
                        entry.GrenadeType = "decoy";
                    // Tags for nades that only trigger at round start
                    if (entry.Description.StartsWith("CT", StringComparison.OrdinalIgnoreCase))
                        entry.TeamTag = "CT";
                    else if (entry.Description.StartsWith("T", StringComparison.OrdinalIgnoreCase))
                        entry.TeamTag = "T";
                    else if (entry.Id.Equals(CrossingId, StringComparison.OrdinalIgnoreCase))
                    {
                        entry.TeamTag = "CT";
                        if(_competitiveMatch) {
                            // Cologne 2026, match 2394900 R5. Re-sampled from the game's
                            // SourceTV recording. Effect is beyond the crossing lane.
                            entry.ProjectilePosition = new Vec3 { X = -181.625f, Y = 2118.125f, Z = -54.3125f };
                            entry.ProjectileVelocity = new Vec3 { X = -481.6f, Y = -430.8f, Z = 272.5f };
                            entry.LandingPosition = new Vec3 { X = -418f, Y = 1607f, Z = -31f };
                        } else {
                            entry.ProjectilePosition = new Vec3 { X = 95f, Y = 2180f, Z = -54f };
                            entry.ProjectileVelocity = new Vec3 { X = -292f, Y = -36f, Z = 145f };
                            entry.LandingPosition = new Vec3 { X = -318f, Y = 2130f, Z = -104f };
                        }
                    }
                    else
                        entry.TeamTag = "";
                }
                _db.AddRange(list);
                loaded += list.Count;
            }
            catch (Exception ex)
            {
                Server.PrintToConsole(
                    $"[NadeSystem] Failed to load {Path.GetFileName(file)}: {ex.Message}");
            }
        }
        IndexCurrentMap();
        Server.PrintToConsole($"[NadeSystem] Loaded {loaded} grenades from {DataDir}");
    }

    // A recorded landing can depend on a door being open or a vent being
    // cleared. These replays returned into the team's own space in the local
    // game. Keep the source library intact, including the non-match modes.
    private static bool UnsafeMatchRecording(string map, string kind, string id) => (map,kind,id) switch {
        ("de_dust2","he","1da8ec39-f234-4d65-8950-ad63c1a47de9") => true,
        ("de_nuke","molotov","210bed32-2e19-440c-90ee-120ce14e43a2") => true,
        ("de_nuke","he","b42cb457-b088-4b8d-8bee-8577bcee5317") => true,
        ("de_nuke","molotov","91817279-bcda-4c3d-acca-26b31f35c7f8") => true,
        ("de_nuke","he","8fce7675-42b3-447e-afb4-70c1547bd982") => true,
        // Repeated self-damage also reproduced close to the annotated start.
        ("de_dust2","molotov","d58eab36-79a5-4304-9b2f-56c2fd1149ad") => true,
        ("de_nuke","molotov","ddd11bd5-78dd-4cd1-9355-75171f15eda4") => true,
        _ => false
    };
    private void IndexCurrentMap()
    {
        // The first plugin load may precede OnMapStart. Index nothing until a name exists.
        string map=Server.MapName?.ToLowerInvariant() ?? "";
        _mapNades = _db.Where(g => string.Equals(g.MapName,map,StringComparison.OrdinalIgnoreCase) &&
            (!_competitiveMatch || !UnsafeMatchRecording(map,g.GrenadeType,g.Id))).ToList();
        BuildGrenadeIndexes();
    }

    // * Rebuilds record lookups and ordered trigger-zone buckets for the active map
    private void BuildGrenadeIndexes()
    {
        _mapNadesById.Clear();
        _grenadeZoneGrid.Clear();
        foreach (var grenade in _mapNades)
        {
            // Preserve FirstOrDefault order, including IDs shared by different types.
            // GrenadeType has already been normalized by LoadDb.
            _mapNadesById.TryAdd((grenade.Id, null), grenade);
            _mapNadesById.TryAdd((grenade.Id, grenade.GrenadeType), grenade);

            // Crossing HE is scheduled centrally. Never let a zone roll bypass a skip or cancellation.
            if(_competitiveMatch && IsDust2CrossHe(grenade))continue;
            float radius = grenade.GrenadeType == "decoy"
                ? 200f
                : (!string.IsNullOrEmpty(grenade.TeamTag) ? 165f : grenade.ZoneRadius);
            var minCell = GetGrenadeZoneGridCell(grenade.ZoneX - radius, grenade.ZoneY - radius);
            var maxCell = GetGrenadeZoneGridCell(grenade.ZoneX + radius, grenade.ZoneY + radius);

            for (int cellX = minCell.X; cellX <= maxCell.X; cellX++)
            {
                for (int cellY = minCell.Y; cellY <= maxCell.Y; cellY++)
                {
                    var key = (cellX, cellY);
                    if (!_grenadeZoneGrid.TryGetValue(key, out var bucket))
                    {
                        bucket = new List<GrenadeData>();
                        _grenadeZoneGrid[key] = bucket;
                    }
                    if (grenade.Id.Equals(CrossingId, StringComparison.OrdinalIgnoreCase))
                        bucket.Insert(0, grenade);
                    else
                        bucket.Add(grenade);
                }
            }
        }
    }

    private GrenadeData? FindMapGrenade(string id, string? type = null)
        => _mapNadesById.GetValueOrDefault((id, type));

    // * Converts world coordinates to a stable grid key including negative coordinates
    private static (int X, int Y) GetGrenadeZoneGridCell(float x, float y)
    {
        return ((int)MathF.Floor(x / GrenadeZoneGridSize),
            (int)MathF.Floor(y / GrenadeZoneGridSize));
    }

}
