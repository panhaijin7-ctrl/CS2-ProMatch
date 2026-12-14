using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Core.Attributes.Registration;
using CounterStrikeSharp.API.Modules.Commands;
using CounterStrikeSharp.API.Modules.Memory;
using CounterStrikeSharp.API.Modules.Memory.DynamicFunctions;
using CounterStrikeSharp.API.Modules.Timers;
using CounterStrikeSharp.API.Modules.Utils;
using Microsoft.Extensions.Logging;

namespace PlayerKnifeCustomizer;

public sealed class PlayerKnifeCustomizerPlugin : BasePlugin
{
    public override string ModuleName => "PlayerCosmetics";
    public override string ModuleVersion => "0.3.1-local.9";
    public override string ModuleAuthor => "CS2BotImproverPlus contributors";
    public override string ModuleDescription => "Applies Panel-defined player cosmetic presets";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
        NumberHandling = JsonNumberHandling.AllowReadingFromString,
    };

    private readonly Dictionary<ushort, HashSet<int>> _validPaints = new();
    private readonly Dictionary<ushort, List<WeaponSkinEntry>> _skinCatalog = new();
    private readonly HashSet<(ushort DefIndex, int Paint)> _legacyPaints = new();
    private KnifeConfig _config = new();
    private MemoryFunctionWithReturn<nint, string, float, int>? _setAttrByName;
    private readonly HashSet<uint> _pendingWeapons = new();
    private readonly Dictionary<uint, (ulong Id, ushort Model, int Paint, int Seed, float Wear)> _gloves = new();
    private readonly record struct WeaponAppearance(ushort Model, int Paint, int Seed, float Wear,
        string Name, bool StatTrak, int Count, bool Souvenir);
    private readonly Dictionary<uint, (ulong Id, WeaponAppearance Appearance)> _appliedWeapons = new();
    private readonly Dictionary<ulong, (byte Team, ushort Model)> _survivingKnives = new();
    private bool _observedBotKnife;
    private bool _applyErrorLogged;
    private (ushort Knife, int Paint)? _lastConfirmedKnife;
    private DateTime _configWriteUtc;
    private DateTime _gunConfigWriteUtc;

    private string ConfigPath => Path.Combine(ModuleDirectory, "player_knife_presets.json");
    private string GunConfigPath => Path.Combine(ModuleDirectory, "player_gun_presets.json");
    private string CatalogPath => Path.Combine(ModuleDirectory, "weapon_skins.json");

    public override void Load(bool hotReload)
    {
        LoadCatalog();
        LoadConfig();

        AddCommand("css_cs2bi_knives_reload", "Reload player knife presets", OnReloadCommand);
        AddCommand("css_cs2bi_knives_status", "Show player knife preset status", OnStatusCommand);

        try
        {
            // Use the attribute writer from CS2-Bot-Randomizer v1.3.6 for this CS2 build.
            _setAttrByName = new MemoryFunctionWithReturn<nint, string, float, int>(
                RuntimeInformation.IsOSPlatform(OSPlatform.Linux)
                    ? "55 48 89 E5 41 57 41 56 41 55 49 89 FD 41 54 53 48 89 F3 48 83 EC ? F3 0F 11 85"
                    : "48 89 4C 24 ? 53 41 55 41 56");
        }
        catch (Exception ex)
        {
            Logger.LogError("[PlayerKnifeCustomizer] Attribute signature unavailable: {Message}", ex.Message);
            _setAttrByName = null;
        }

        RegisterListener<Listeners.OnEntitySpawned>(OnWeaponSpawned);
        RegisterListener<Listeners.OnServerPostEntityThink>(FinishNewWeapons);
        RegisterListener<Listeners.OnEntityDeleted>(entity => {
            uint key = entity.EntityHandle.Raw;
            _appliedWeapons.Remove(key);
            _gloves.Remove(key);
            _pendingWeapons.Remove(key);
        });
        RegisterListener<Listeners.OnMapStart>(_ => {
            _appliedWeapons.Clear(); _pendingWeapons.Clear(); _gloves.Clear(); _survivingKnives.Clear(); _observedBotKnife = false;
        });
        RegisterEventHandler<EventPlayerSpawn>(OnPlayerSpawn);
        RegisterEventHandler<EventRoundEnd>(OnRoundEnd);
        RegisterEventHandler<EventPlayerDisconnect>((ev, _) => {
            if (ev.Userid is { IsValid: true } p) _survivingKnives.Remove(p.SteamID);
            return HookResult.Continue;
        });
        RegisterEventHandler<EventRoundMvp>(OnRoundMvp, HookMode.Pre);
        RegisterEventHandler<EventItemPickup>(OnItemPickup);
        RegisterEventHandler<EventPlayerDeath>(OnPlayerDeath);
        AddTimer(1f, RefreshActiveLoadouts, TimerFlags.REPEAT);
        VirtualFunctions.GiveNamedItemFunc.Hook(OnGiveNamedItemPost, HookMode.Post);
    }

    public override void Unload(bool hotReload)
    {
        VirtualFunctions.GiveNamedItemFunc.Unhook(OnGiveNamedItemPost, HookMode.Post);
    }

    private HookResult OnGiveNamedItemPost(DynamicHook hook)
    {
        if (_setAttrByName == null || !_config.Enabled) return HookResult.Continue;
        try
        {
            var itemServices = hook.GetParam<CCSPlayer_ItemServices>(0);
            var weapon = hook.GetReturn<CBasePlayerWeapon>();
            var player = GetPlayerFromItemServices(itemServices);
            if (!CanApplyToPlayer(player) || weapon == null || !weapon.IsValid)
                return HookResult.Continue;

            ushort defIndex = weapon.AttributeManager?.Item?.ItemDefinitionIndex ?? 0;
            if (defIndex == 0 || IsKnifeDefIndex(defIndex) || !_config.GunPresets.ContainsKey(defIndex))
                return HookResult.Continue;

            // A GiveNamedItem post-hook can expose an entity before both econ
            // attribute lists are initialized. Calling the native setter here
            // caused repeatable CoreCLR access violations. Resolve the entity
            // from its handle on the next frame, after engine initialization.
            var handle = new CHandle<CBasePlayerWeapon>(weapon.EntityHandle.Raw);
            _pendingWeapons.Add(handle.Raw);
            Server.NextFrame(() => TryApplyPurchasedWeapon(handle, defIndex));
        }
        catch (Exception ex)
        {
            LogApplyError("purchased weapon", ex);
        }
        return HookResult.Continue;
    }

    private void TryApplyPurchasedWeapon(CHandle<CBasePlayerWeapon> handle, ushort expectedDefIndex)
    {
        try
        {
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid || !HasEligibleHumanOwner(weapon)) return;

            var item = weapon.AttributeManager?.Item;
            if (item == null || !HasReadyAttributeLists(item) ||
                item.ItemDefinitionIndex != expectedDefIndex)
                return;

            ApplyPresetForCurrentDefinition(weapon);
        }
        catch (Exception ex)
        {
            LogApplyError("deferred purchased weapon", ex);
        }
    }

    private static CCSPlayerController? GetPlayerFromItemServices(CCSPlayer_ItemServices itemServices)
    {
        var pawn = itemServices.Pawn.Value;
        if (pawn == null || !pawn.IsValid || pawn.Controller.Value == null || !pawn.Controller.IsValid)
            return null;
        var player = new CCSPlayerController(pawn.Controller.Value.Handle);
        return player.IsValid ? player : null;
    }

    public HookResult OnPlayerSpawn(EventPlayerSpawn @event, GameEventInfo _)
    {
        RefreshPanelPresets();
        var player = @event.Userid;
        if (!_observedBotKnife && player is { IsValid: true, IsBot: true })
            AddTimer(0.5f, () => ObserveBotKnife(player), TimerFlags.STOP_ON_MAPCHANGE);
        if (!CanApplyToPlayer(player)) return HookResult.Continue;

        ApplyDefaultKnifeDeferred(player!, 0.0f);
        ApplyDefaultKnifeDeferred(player!, 0.10f);
        ApplyDefaultKnifeDeferred(player!, 0.25f);
        ApplyGloveDeferred(player!, 0.0f);
        ApplyGloveDeferred(player!, 0.10f);
        ApplyGloveDeferred(player!, 0.25f);
        ApplyGunPresetsDeferred(player!, 0.10f);
        ApplyGunPresetsDeferred(player!, 0.25f);
        ApplyMusicKit(player!);
        return HookResult.Continue;
    }

    public HookResult OnRoundMvp(EventRoundMvp @event, GameEventInfo _)
    {
        var player = @event.Userid;
        if (!CanApplyToPlayer(player) || _config.MusicKitId <= 0)
            return HookResult.Continue;

        ApplyMusicKit(player!);
        @event.Musickitid = _config.MusicKitId;
        @event.Nomusic = 0;
        return HookResult.Continue;
    }

    private void ApplyMusicKit(CCSPlayerController player)
    {
        if (!CanApplyToPlayer(player) || _config.MusicKitId <= 0)
            return;

        if (player.MusicKitID != _config.MusicKitId)
        {
            player.MusicKitID = _config.MusicKitId;
            Utilities.SetStateChanged(player, "CCSPlayerController", "m_iMusicKitID");
        }
        if (player.InventoryServices != null && player.InventoryServices.MusicID != _config.MusicKitId)
            player.InventoryServices.MusicID = (ushort)_config.MusicKitId;
    }

    public HookResult OnItemPickup(EventItemPickup @event, GameEventInfo _)
    {
        var player = @event.Userid;
        if (!_config.ApplyOnPickup || !CanApplyToPlayer(player))
            return HookResult.Continue;

        bool knifePickup = IsKnifeName(@event.Item);
        Server.NextFrame(() =>
        {
            if (knifePickup) SyncPickedUpKnife(player!);
            ApplyPresetsToInventory(player!);
        });
        AddTimer(0.10f, () => ApplyPresetsToInventory(player!), TimerFlags.STOP_ON_MAPCHANGE);
        return HookResult.Continue;
    }

    private void SyncPickedUpKnife(CCSPlayerController player)
    {
        if (!CanApplyToPlayer(player) || !player.PawnIsAlive) return;
        var weapons = player.PlayerPawn.Value?.WeaponServices?.MyWeapons;
        if (weapons == null) return;
        foreach (var handle in weapons)
        {
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid || !IsKnifeName(weapon.DesignerName)) continue;
            var item = weapon.AttributeManager.Item;
            ushort model = item.ItemDefinitionIndex;
            var data = weapon.As<CCSWeaponBase>().VData?.Name;
            if (!IsKnifeDefIndex(model)) model = ModelFromWeaponName(data);
            if (!IsKnifeDefIndex(model)) continue;
            SetKnifeDefinition(weapon, model);
            weapon.AcceptInput("ChangeSubclass", value: model.ToString());
            Utilities.SetStateChanged(weapon, "CBaseEntity", "m_nSubclassID");
            Logger.LogInformation("Picked up knife def={Model} native={Data} now={Current}", model, data,
                weapon.As<CCSWeaponBase>().VData?.Name);
        }
    }

    public HookResult OnPlayerDeath(EventPlayerDeath @event, GameEventInfo _)
    {
        var attacker = @event.Attacker;
        var victim = @event.Userid;
        if (victim is {IsValid: true, IsBot: false}) _survivingKnives.Remove(victim.SteamID);
        if (!CanApplyToPlayer(attacker) || victim == null || !victim.IsValid || attacker == victim)
            return HookResult.Continue;

        var weapon = attacker!.PlayerPawn.Value?.WeaponServices?.ActiveWeapon.Value;
        if (weapon == null || !weapon.IsValid)
            return HookResult.Continue;

        ushort defIndex = weapon.AttributeManager?.Item?.ItemDefinitionIndex ?? 0;
        if (!TryGetPreset(defIndex, out var preset) || !preset.StatTrakEnabled)
            return HookResult.Continue;

        preset.StatTrakCount++;
        ApplyStatTrak(weapon, preset);
        SaveConfig();
        return HookResult.Continue;
    }

    private HookResult OnRoundEnd(EventRoundEnd ev, GameEventInfo info)
    {
        _survivingKnives.Clear();
        foreach (var p in Utilities.GetPlayers().Where(CanApplyToPlayer))
        {
            if (!p.PawnIsAlive || p.PlayerPawn.Value?.WeaponServices == null) continue;
            foreach (var handle in p.PlayerPawn.Value.WeaponServices.MyWeapons)
            {
                var w = handle.Value;
                if (w == null || !w.IsValid || !IsKnifeName(w.DesignerName)) continue;
                ushort model = w.AttributeManager.Item.ItemDefinitionIndex;
                if (IsKnifeDefIndex(model)) _survivingKnives[p.SteamID] = (p.TeamNum, model);
                break;
            }
        }
        return HookResult.Continue;
    }

    private void ApplySpawnKnife(CCSPlayerController player, CBasePlayerWeapon weapon, bool forceDefault = false)
    {
        ushort model = weapon.AttributeManager.Item.ItemDefinitionIndex;
        ushort native = ModelFromWeaponName(weapon.As<CCSWeaponBase>().VData?.Name);
        if (!IsKnifeDefIndex(model)) model = native;
        if (forceDefault) model = _config.DefaultKnifeDefIndex;
        else if (!IsKnifeDefIndex(model))
            model = _survivingKnives.TryGetValue(player.SteamID, out var saved) && saved.Team == player.TeamNum
                ? saved.Model : _config.DefaultKnifeDefIndex;

        if (!IsKnifeDefIndex(model)) return;
        if (native != model)
        {
            weapon.AcceptInput("ChangeSubclass", value: model.ToString());
            Utilities.SetStateChanged(weapon, "CBaseEntity", "m_nSubclassID");
        }
        if (_config.Presets.TryGetValue(model, out var preset)) ApplyPreset(weapon, model, preset);
        else SetKnifeDefinition(weapon, model);
    }

    private void ApplyDefaultKnifeDeferred(CCSPlayerController player, float delay, bool forceDefault = false)
    {
        void Apply()
        {
            if (!CanApplyToPlayer(player)) return;
            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid) return;

            var weapons = pawn.WeaponServices?.MyWeapons;
            if (weapons == null) return;
            foreach (var handle in weapons)
            {
                var weapon = handle.Value;
                if (weapon == null || !weapon.IsValid || !IsKnifeName(weapon.DesignerName)) continue;

                ApplySpawnKnife(player, weapon, forceDefault);
                break;
            }
        }

        if (delay <= 0) Server.NextFrame(Apply);
        else AddTimer(delay, Apply, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ApplyPresetsToInventory(CCSPlayerController player)
    {
        if (!CanApplyToPlayer(player)) return;
        var pawn = player.PlayerPawn.Value;
        if (pawn == null || !pawn.IsValid) return;

        var weapons = pawn.WeaponServices?.MyWeapons;
        if (weapons == null) return;
        foreach (var handle in weapons)
        {
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid) continue;
            ApplyPresetForCurrentDefinition(weapon);
        }
    }

    private void ApplyGunPresetsDeferred(CCSPlayerController player, float delay)
    {
        AddTimer(delay, () => ApplyPresetsToInventory(player), TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void RefreshPanelPresets()
    {
        if (File.GetLastWriteTimeUtc(ConfigPath) != _configWriteUtc ||
            File.GetLastWriteTimeUtc(GunConfigPath) != _gunConfigWriteUtc)
            LoadConfig();
    }

    private void RefreshActiveLoadouts()
    {
        var previous = _config;
        RefreshPanelPresets();
        if (!_config.Enabled || !_config.ApplyToHumanPlayers) return;
        foreach (var player in Utilities.GetPlayers().Where(CanApplyToPlayer))
        {
            ApplyMusicKit(player);
            if (ReferenceEquals(previous, _config) || !player.PawnIsAlive) continue;
            if (previous.DefaultKnifeDefIndex != _config.DefaultKnifeDefIndex)
                ApplyDefaultKnifeDeferred(player, 0, true);
            ApplyPresetsToInventory(player);
            ApplyGloveDeferred(player, 0);
        }
    }

    private void OnWeaponSpawned(CEntityInstance entity)
    {
        if (entity.IsValid && entity.DesignerName.StartsWith("weapon_", StringComparison.Ordinal))
            _pendingWeapons.Add(entity.EntityHandle.Raw);
    }

    private void FinishNewWeapons()
    {
        if (_pendingWeapons.Count == 0) return;
        var pending = _pendingWeapons.ToArray();
        _pendingWeapons.Clear();
        foreach (uint key in pending)
        {
            var handle = new CHandle<CBasePlayerWeapon>(key);
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid) continue;
            if (weapon.OwnerEntity.Value == null)
            {
                if (IsKnifeName(weapon.DesignerName)) ApplyGroundKnife(handle);
                continue;
            }
            if (!HasEligibleHumanOwner(weapon)) continue;
            if (IsKnifeName(weapon.DesignerName) && !IsKnifeDefIndex(weapon.AttributeManager.Item.ItemDefinitionIndex))
            {
                var owner = weapon.OwnerEntity.Value?.As<CCSPlayerPawn>().Controller.Value;
                if (owner is { IsValid: true }) ApplySpawnKnife(new CCSPlayerController(owner.Handle), weapon);
            }
            else ApplyPresetForCurrentDefinition(weapon);
        }
    }

    private static ushort ModelFromWeaponName(string? name) =>
        name switch
        {
            "weapon_bayonet" => 500,
            "weapon_knife_css" => 503,
            "weapon_knife_flip" => 505,
            "weapon_knife_gut" => 506,
            "weapon_knife_karambit" => 507,
            "weapon_knife_m9_bayonet" => 508,
            "weapon_knife_tactical" => 509,
            "weapon_knife_falchion" => 512,
            "weapon_knife_survival_bowie" => 514,
            "weapon_knife_butterfly" => 515,
            "weapon_knife_push" => 516,
            "weapon_knife_cord" => 517,
            "weapon_knife_canis" => 518,
            "weapon_knife_ursus" => 519,
            "weapon_knife_gypsy_jackknife" => 520,
            "weapon_knife_outdoor" => 521,
            "weapon_knife_stiletto" => 522,
            "weapon_knife_widowmaker" => 523,
            "weapon_knife_skeleton" => 525,
            "weapon_knife_kukri" => 526,
            _ => 0
        };

    private void ApplyGroundKnife(CounterStrikeSharp.API.Modules.Utils.CHandle<CBasePlayerWeapon> handle)
    {
        var knife = handle.Value;
        if (knife == null || !knife.IsValid || knife.OwnerEntity.Value != null) return;
        if (_appliedWeapons.ContainsKey(handle.Raw)) return;
        RefreshPanelPresets();
        if (!_config.Enabled || !_config.ApplyToHumanPlayers) return;
        var item = knife.AttributeManager?.Item;
        if (item == null) return;
        var dataName = knife.As<CCSWeaponBase>().VData?.Name;
        ushort model = item.ItemDefinitionIndex;
        if (!IsKnifeDefIndex(model)) model = ModelFromWeaponName(dataName);
        if (!IsKnifeDefIndex(model)) model = ModelFromWeaponName(knife.DesignerName);
        Logger.LogInformation("Ground entity {Name}, item {Definition}, data {DataName}, subclass {Subclass}, resolved {Model}",
            knife.DesignerName, item.ItemDefinitionIndex, dataName, knife.SubclassID.Value, model);
        if (!IsKnifeDefIndex(model)) return;
        if (!_config.Presets.TryGetValue(model, out var preset)) {
            SetKnifeDefinition(knife, model);
            return;
        }
        var players = Utilities.GetPlayers().Where(CanApplyToPlayer).Take(2).ToArray();
        ulong ownerId = players.Length == 1 ? players[0].SteamID : 0;
        if (players.Length == 1 && players[0].PawnIsAlive)
        {
            var player = players[0];
            Server.NextFrame(() => IssueGroundKnife(handle, player, model, preset));
        }
        else ApplyPreset(knife, model, preset, ownerId);
    }

    private void IssueGroundKnife(CHandle<CBasePlayerWeapon> ground, CCSPlayerController player, ushort model, KnifePreset preset)
    {
        var original = ground.Value;
        if (original == null || !original.IsValid || original.OwnerEntity.Value != null || !CanApplyToPlayer(player)) return;
        var pawn = player.PlayerPawn.Value;
        var services = pawn?.ItemServices?.As<CCSPlayer_ItemServices>();
        var inventory = pawn?.WeaponServices?.MyWeapons;
        if (services == null || inventory == null || original.AbsOrigin == null) return;
        var before = inventory.Select(h => h.Raw).ToHashSet();
        // Only request the registered base entity. Cosmetic VData names may not
        // have a networked entity class of their own.
        string? className = original.As<CCSWeaponBase>().VData?.Name;
        if (className == null || ModelFromWeaponName(className) != model) return;
        var given = player.GiveNamedItem<CBasePlayerWeapon>(player.TeamNum == 2 ? "weapon_knife_t" : "weapon_knife");
        if (given == null || !given.IsValid || before.Contains(given.EntityHandle.Raw))
        {
            ApplyPreset(original, model, preset, player.SteamID);
            return;
        }
        var initialModel = given.As<CCSWeaponBase>().VData?.Name;
        if (ModelFromWeaponName(initialModel) != model)
            given.AcceptInput("ChangeSubclass", value: model.ToString());
        Utilities.SetStateChanged(given, "CBaseEntity", "m_nSubclassID");
        if (!ApplyPreset(given, model, preset, player.SteamID))
        {
            services.DropActivePlayerWeapon(given);
            RetireGroundWeapon(new CHandle<CBasePlayerWeapon>(given.EntityHandle.Raw));
            return;
        }
        if (given.OwnerEntity.Value != null) services.DropActivePlayerWeapon(given);
        if (given.OwnerEntity.Value != null)
        {
            return;
        }
        given.Teleport(original.AbsOrigin, original.AbsRotation, original.AbsVelocity);
        RetireGroundWeapon(ground);
        Logger.LogInformation("Issued and dropped selected knife model={Model} paint={Paint} native={Class} initial={Initial}",
            model, preset.Paint, className, initialModel);
    }

    private void RetireGroundWeapon(CHandle<CBasePlayerWeapon> handle)
    {
        AddTimer(0.15f, () =>
        {
            var weapon = handle.Value;
            if (weapon is { IsValid: true } && weapon.OwnerEntity.Value == null) weapon.Remove();
        }, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private bool ApplyPresetForCurrentDefinition(CBasePlayerWeapon weapon)
    {
        ushort defIndex = weapon.AttributeManager?.Item?.ItemDefinitionIndex ?? 0;
        if (defIndex == 0 || !TryGetPreset(defIndex, out var preset)) return false;
        return ApplyPreset(weapon, defIndex, preset);
    }

    private bool TryGetPreset(ushort defIndex, out KnifePreset preset)
    {
        Dictionary<ushort, KnifePreset> presets = IsKnifeDefIndex(defIndex)
            ? _config.Presets
            : _config.GunPresets;
        return presets.TryGetValue(defIndex, out preset!);
    }

    private bool ApplyPreset(CBasePlayerWeapon weapon, ushort defIndex, KnifePreset preset, ulong ownerId = 0)
    {
        if (_setAttrByName == null || !weapon.IsValid || !ValidatePreset(defIndex, preset)) return false;

        try
        {
            var item = weapon.AttributeManager?.Item;
            if (item == null || !HasReadyAttributeLists(item)) return false;

            bool isKnife = IsKnifeDefIndex(defIndex);
            var appearance = new WeaponAppearance(defIndex, preset.Paint, preset.Seed, preset.Wear,
                preset.NameTag ?? string.Empty, preset.StatTrakEnabled, preset.StatTrakCount, preset.SouvenirEnabled);
            if (ownerId == 0 && weapon.OwnerEntity.Value is { IsValid: true } pawn)
                ownerId = pawn.As<CCSPlayerPawn>().Controller.Value?.SteamID ?? 0;
            if (_appliedWeapons.TryGetValue(weapon.EntityHandle.Raw, out var applied)
                && applied.Appearance == appearance && item.ItemID == applied.Id && item.Initialized
                && (ownerId == 0 || item.AccountID == (uint)ownerId)
                && item.ItemDefinitionIndex == defIndex && weapon.FallbackPaintKit == preset.Paint
                && item.NetworkedDynamicAttributes.Attributes.Count >= 3)
                return true;

            item.ItemDefinitionIndex = defIndex;
            item.EntityQuality = preset.SouvenirEnabled ? (byte)12
                : preset.StatTrakEnabled ? (byte)9 : (byte)3;
            item.CustomName = preset.NameTag ?? string.Empty;
            item.AttributeList.Attributes.RemoveAll();
            item.NetworkedDynamicAttributes.Attributes.RemoveAll();
            item.Initialized = true;
            AssignItemId(item);
            if (ownerId != 0)
            {
                item.AccountID = (uint)ownerId;
                weapon.OriginalOwnerXuidLow = (uint)ownerId;
                weapon.OriginalOwnerXuidHigh = (uint)(ownerId >> 32);
            }

            weapon.FallbackPaintKit = preset.Paint;
            weapon.FallbackSeed = preset.Seed;
            weapon.FallbackWear = preset.Wear;
            weapon.FallbackStatTrak = preset.StatTrakEnabled ? preset.StatTrakCount : -1;

            SetTextureAttributes(item.NetworkedDynamicAttributes.Handle, preset);
            SetTextureAttributes(item.AttributeList.Handle, preset);
            if (preset.StatTrakEnabled && !preset.SouvenirEnabled) ApplyStatTrak(weapon, preset);

            SyncWeapon(weapon);
            _appliedWeapons[weapon.EntityHandle.Raw] = (item.ItemID, appearance);
            LogKnifeState(isKnife ? "panel knife" : "panel gun", weapon);
            if (!isKnife)
            {
                bool legacyModel = _legacyPaints.Contains((defIndex, preset.Paint));
                weapon.AcceptInput("SetBodygroup", value: $"body,{(legacyModel ? 1 : 0)}");
            }
            if (IsKnifeDefIndex(defIndex) && _lastConfirmedKnife != (defIndex, preset.Paint) &&
                item.ItemDefinitionIndex == defIndex && weapon.FallbackPaintKit == preset.Paint)
            {
                _lastConfirmedKnife = (defIndex, preset.Paint);
                Logger.LogInformation("Applied player knife {Knife} with paint kit {Paint}", defIndex, preset.Paint);
            }
            return true;
        }
        catch (Exception ex)
        {
            LogApplyError($"defindex {defIndex}", ex);
            return false;
        }
    }

    private void ApplyGloveDeferred(CCSPlayerController player, float delay)
    {
        if (!_config.Glove.Enabled) return;

        void Apply()
        {
            if (!CanApplyToPlayer(player)) return;
            var pawn = player.PlayerPawn.Value;
            if (pawn == null || !pawn.IsValid) return;
            ApplyGlove(pawn, _config.Glove, player.SteamID);
        }

        if (delay <= 0) Server.NextFrame(Apply);
        else AddTimer(delay, Apply, TimerFlags.STOP_ON_MAPCHANGE);
    }

    private void ApplyGlove(CCSPlayerPawn pawn, GlovePreset preset, ulong ownerId)
    {
        if (_setAttrByName == null || !preset.Enabled || preset.DefIndex == 0 || preset.Paint <= 0) return;

        try
        {
            var item = pawn.EconGloves;
            if (!HasReadyAttributeLists(item)) return;
            if (_gloves.TryGetValue(pawn.EntityHandle.Raw, out var old)
                && old == (item.ItemID, preset.DefIndex, preset.Paint, preset.Seed, preset.Wear)
                && item.Initialized && item.ItemDefinitionIndex == preset.DefIndex && item.AccountID == (uint)ownerId)
                return;
            item.NetworkedDynamicAttributes.Attributes.RemoveAll();
            item.AttributeList.Attributes.RemoveAll();
            item.ItemDefinitionIndex = preset.DefIndex;
            AssignItemId(item);
            item.AccountID = (uint)ownerId;

            SetTextureAttributes(item.NetworkedDynamicAttributes.Handle, preset.Paint, preset.Seed, preset.Wear);
            SetTextureAttributes(item.AttributeList.Handle, preset.Paint, preset.Seed, preset.Wear);
            item.Initialized = true;
            SyncItemFields(pawn, "CCSPlayerPawn", "m_EconGloves", 0);
            pawn.EconGlovesChanged++;
            Utilities.SetStateChanged(pawn, "CCSPlayerPawn", "m_nEconGlovesChanged");
            _gloves[pawn.EntityHandle.Raw] = (item.ItemID, preset.DefIndex, preset.Paint, preset.Seed, preset.Wear);
            Logger.LogInformation("Glove model={Model} paint={Paint} change={Change}", preset.DefIndex, preset.Paint, pawn.EconGlovesChanged);

            pawn.AcceptInput("SetBodygroup", value: "first_or_third_person,0");
            AddTimer(0.20f, () =>
            {
                if (pawn.IsValid)
                    pawn.AcceptInput("SetBodygroup", value: "first_or_third_person,1");
            }, TimerFlags.STOP_ON_MAPCHANGE);
        }
        catch (Exception ex)
        {
            LogApplyError("gloves", ex);
        }
    }

    private void SetTextureAttributes(nint handle, KnifePreset preset)
    {
        SetTextureAttributes(handle, preset.Paint, preset.Seed, preset.Wear);
    }

    private void SetTextureAttributes(nint handle, int paint, int seed, float wear)
    {
        if (handle == nint.Zero) return;
        _setAttrByName!.Invoke(handle, "set item texture prefab", paint);
        _setAttrByName.Invoke(handle, "set item texture seed", seed);
        _setAttrByName.Invoke(handle, "set item texture wear", wear);
    }

    private void ApplyStatTrak(CBasePlayerWeapon weapon, KnifePreset preset)
    {
        if (_setAttrByName == null) return;
        var item = weapon.AttributeManager?.Item;
        if (item == null) return;

        nint networkedHandle = item.NetworkedDynamicAttributes.Handle;
        nint attributeHandle = item.AttributeList.Handle;
        if (networkedHandle == nint.Zero || attributeHandle == nint.Zero) return;

        float count = BitConverter.Int32BitsToSingle(preset.StatTrakCount);
        _setAttrByName.Invoke(networkedHandle, "kill eater", count);
        _setAttrByName.Invoke(networkedHandle, "kill eater score type", 0);
        _setAttrByName.Invoke(attributeHandle, "kill eater", count);
        _setAttrByName.Invoke(attributeHandle, "kill eater score type", 0);
        weapon.FallbackStatTrak = preset.StatTrakCount;
        SyncWeapon(weapon);
    }

    private bool ValidatePreset(ushort defIndex, KnifePreset preset)
    {
        if (preset.Paint <= 0 || preset.Seed is < 0 or > 1000 || preset.Wear is < 0 or > 1)
            return false;
        if (_validPaints.TryGetValue(defIndex, out var paints) && !paints.Contains(preset.Paint))
            return false;
        if (preset.StatTrakEnabled && preset.SouvenirEnabled)
            return false;
        WeaponSkinEntry? skin = FindSkin(defIndex, preset.Paint);
        if (skin == null) return IsKnifeDefIndex(defIndex);
        return (!preset.StatTrakEnabled || skin.StatTrak) &&
               (!preset.SouvenirEnabled || skin.Souvenir) &&
               preset.Wear >= skin.MinWear && preset.Wear <= skin.MaxWear;
    }

    private bool CanApplyToPlayer(CCSPlayerController? player) =>
        _config.Enabled && _config.ApplyToHumanPlayers && player is { IsValid: true, IsBot: false, IsHLTV: false };

    private static bool IsKnifeName(string? name) =>
        !string.IsNullOrWhiteSpace(name) && (name.Contains("knife", StringComparison.OrdinalIgnoreCase)
                                             || name.Contains("bayonet", StringComparison.OrdinalIgnoreCase));

    private static bool IsKnifeDefIndex(ushort defIndex) => defIndex is >= 500 and <= 526;

    private bool HasEligibleHumanOwner(CBasePlayerWeapon weapon)
    {
        try
        {
            var owner = weapon.OwnerEntity.Value;
            if (owner == null || !owner.IsValid) return false;
            var pawn = new CCSPlayerPawn(owner.Handle);
            var controller = pawn.Controller.Value;
            if (controller == null || !controller.IsValid) return false;
            return CanApplyToPlayer(new CCSPlayerController(controller.Handle));
        }
        catch
        {
            return false;
        }
    }

    private static bool HasReadyAttributeLists(CEconItemView item) =>
        item.AttributeList.Handle != nint.Zero &&
        item.NetworkedDynamicAttributes.Handle != nint.Zero;

    private void ObserveBotKnife(CCSPlayerController player)
    {
        if (_observedBotKnife || !player.IsValid) return;
        var weapons = player.PlayerPawn.Value?.WeaponServices?.MyWeapons;
        if (weapons == null) return;
        foreach (var handle in weapons)
        {
            var weapon = handle.Value;
            if (weapon == null || !weapon.IsValid || !IsKnifeName(weapon.DesignerName)
                || weapon.FallbackPaintKit <= 0) continue;
            LogKnifeState("bot", weapon);
            _observedBotKnife = true;
            return;
        }
    }

    private void LogKnifeState(string source, CBasePlayerWeapon weapon)
    {
        var item = weapon.AttributeManager.Item;
        Logger.LogInformation("Knife {Source} model={Model} paint={Paint} initialized={Init} idHigh={High} static={Static} dynamic={Dynamic}",
            source, item.ItemDefinitionIndex, weapon.FallbackPaintKit, item.Initialized, item.ItemIDHigh,
            item.AttributeList.Attributes.Count, item.NetworkedDynamicAttributes.Attributes.Count);
    }

    private static void SetKnifeDefinition(CBasePlayerWeapon weapon, ushort model)
    {
        var item = weapon.AttributeManager.Item;
        if (item.ItemDefinitionIndex == model) return;
        item.ItemDefinitionIndex = model;
        var offset = Schema.GetSchemaOffset("CAttributeContainer", "m_Item")
            + Schema.GetSchemaOffset("CEconItemView", "m_iItemDefinitionIndex");
        Utilities.SetStateChanged(weapon, "CEconEntity", "m_AttributeManager", offset);
    }

    private static void SyncWeapon(CBasePlayerWeapon weapon)
    {
        var item = Schema.GetSchemaOffset("CAttributeContainer", "m_Item");
        SyncItemFields(weapon, "CEconEntity", "m_AttributeManager", item);
        foreach (var field in WeaponFields) Utilities.SetStateChanged(weapon, "CEconEntity", field);
    }

    private static void SyncItemFields(CBaseEntity entity, string type, string name, int item)
    {
        foreach (var field in ItemFields)
            Utilities.SetStateChanged(entity, type, name, item + Schema.GetSchemaOffset("CEconItemView", field));
        var attributes = Schema.GetSchemaOffset("CAttributeList", "m_Attributes");
        foreach (var field in AttributeLists)
            Utilities.SetStateChanged(entity, type, name,
                item + Schema.GetSchemaOffset("CEconItemView", field) + attributes);
    }

    private static readonly string[] ItemFields = { "m_iItemDefinitionIndex", "m_iEntityQuality",
        "m_iItemIDHigh", "m_iItemIDLow", "m_iAccountID", "m_bInitialized", "m_szCustomName" };
    private static readonly string[] AttributeLists = { "m_AttributeList", "m_NetworkedDynamicAttributes" };
    private static readonly string[] WeaponFields = { "m_nFallbackPaintKit", "m_nFallbackSeed", "m_flFallbackWear",
        "m_nFallbackStatTrak", "m_OriginalOwnerXuidLow", "m_OriginalOwnerXuidHigh" };

    private static void AssignItemId(CEconItemView item)
    {
        ulong id = (ulong)Random.Shared.NextInt64(1, long.MaxValue);
        item.ItemID = id;
        item.ItemIDLow = (uint)(id & 0xFFFFFFFF);
        item.ItemIDHigh = (uint)(id >> 32);
    }

    private void LoadConfig()
    {
        try
        {
            if (!File.Exists(ConfigPath))
            {
                _config = new KnifeConfig();
                LoadGunConfig();
                SaveConfig();
                return;
            }

            _config = JsonSerializer.Deserialize<KnifeConfig>(File.ReadAllText(ConfigPath), JsonOptions)
                      ?? new KnifeConfig();
            _config.Normalize();
            LoadGunConfig();
            _configWriteUtc = File.GetLastWriteTimeUtc(ConfigPath);
            _applyErrorLogged = false;
        }
        catch (Exception ex)
        {
            _config = new KnifeConfig();
            LoadGunConfig();
            Logger.LogError("[PlayerKnifeCustomizer] Config load failed: {Message}", ex.Message);
        }
    }

    private void SaveConfig()
    {
        string temp = ConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_config, JsonOptions));
        File.Move(temp, ConfigPath, true);
        SaveGunConfig();
    }

    private void LoadGunConfig()
    {
        if (!File.Exists(GunConfigPath))
        {
            if (_config.GunPresets.Count > 0) SaveGunConfig();
            return;
        }
        try
        {
            _config.GunPresets = JsonSerializer.Deserialize<Dictionary<ushort, KnifePreset>>(
                File.ReadAllText(GunConfigPath), JsonOptions) ?? new Dictionary<ushort, KnifePreset>();
            _config.Normalize();
            _gunConfigWriteUtc = File.GetLastWriteTimeUtc(GunConfigPath);
        }
        catch (Exception ex)
        {
            Logger.LogError("[PlayerKnifeCustomizer] Gun preset config load failed: {Message}", ex.Message);
        }
    }

    private void SaveGunConfig()
    {
        string temp = GunConfigPath + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(_config.GunPresets, JsonOptions));
        File.Move(temp, GunConfigPath, true);
        _gunConfigWriteUtc = File.GetLastWriteTimeUtc(GunConfigPath);
    }

    private void LoadCatalog()
    {
        _validPaints.Clear();
        _skinCatalog.Clear();
        _legacyPaints.Clear();
        if (!File.Exists(CatalogPath)) return;

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(CatalogPath));
            foreach (var entry in document.RootElement.EnumerateArray())
            {
                ushort defIndex = (ushort)ReadInt(entry.GetProperty("weapon_defindex"));
                int paint = ReadInt(entry.GetProperty("paint"));
                if (defIndex == 0 || paint <= 0) continue;
                var skin = new WeaponSkinEntry
                {
                    WeaponDefIndex = defIndex,
                    Paint = paint,
                    Name = entry.TryGetProperty("name", out var name) ? name.GetString() ?? $"Paint Kit {paint}" : $"Paint Kit {paint}",
                    MinWear = entry.TryGetProperty("min_wear", out var minWear) ? minWear.GetSingle() : 0f,
                    MaxWear = entry.TryGetProperty("max_wear", out var maxWear) ? maxWear.GetSingle() : 1f,
                    StatTrak = entry.TryGetProperty("stattrak", out var statTrak) && statTrak.GetBoolean(),
                    Souvenir = entry.TryGetProperty("souvenir", out var souvenir) && souvenir.GetBoolean(),
                };
                if (entry.TryGetProperty("legacy_model", out var legacy) && legacy.GetBoolean())
                    _legacyPaints.Add((defIndex, paint));
                if (!_validPaints.TryGetValue(defIndex, out var paints))
                    _validPaints[defIndex] = paints = new HashSet<int>();
                paints.Add(paint);
                if (!_skinCatalog.TryGetValue(defIndex, out var skins))
                    _skinCatalog[defIndex] = skins = new List<WeaponSkinEntry>();
                skins.Add(skin);
            }
            foreach (var skins in _skinCatalog.Values)
                skins.Sort((left, right) => string.Compare(left.Name, right.Name, StringComparison.CurrentCulture));
        }
        catch (Exception ex)
        {
            Logger.LogError("[PlayerKnifeCustomizer] Skin catalog load failed: {Message}", ex.Message);
        }

        static int ReadInt(JsonElement element) => element.ValueKind == JsonValueKind.Number
            ? element.GetInt32()
            : int.TryParse(element.GetString(), out int value) ? value : 0;
    }

    private WeaponSkinEntry? FindSkin(ushort defIndex, int paint) =>
        _skinCatalog.TryGetValue(defIndex, out var skins)
            ? skins.FirstOrDefault(skin => skin.Paint == paint)
            : null;

    private void OnReloadCommand(CCSPlayerController? player, CommandInfo command)
    {
        LoadCatalog();
        LoadConfig();
        string restart = _config.Enabled && _setAttrByName == null ? "; restart CS2 to initialize runtime hooks" : string.Empty;
        command.ReplyToCommand($"[PlayerKnifeCustomizer] reloaded; enabled={_config.Enabled}, knives={_config.Presets.Count}, guns={_config.GunPresets.Count}, music={_config.MusicKitId}{restart}");
    }

    private void OnStatusCommand(CCSPlayerController? player, CommandInfo command)
    {
        command.ReplyToCommand($"[PlayerKnifeCustomizer] enabled={_config.Enabled}, signature={(_setAttrByName == null ? "missing" : "loaded")}, knives={_config.Presets.Count}, guns={_config.GunPresets.Count}, music={_config.MusicKitId}, catalog={_skinCatalog.Values.Sum(skins => skins.Count)}");
    }

    private void LogApplyError(string operation, Exception ex)
    {
        if (_applyErrorLogged) return;
        _applyErrorLogged = true;
        Logger.LogError(ex, "[PlayerKnifeCustomizer] Apply failed during {Operation}", operation);
    }
}

public sealed class KnifeConfig
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("apply_to_human_players")]
    public bool ApplyToHumanPlayers { get; set; } = true;

    [JsonPropertyName("apply_on_pickup")]
    public bool ApplyOnPickup { get; set; } = true;

    [JsonPropertyName("default_knife_defindex")]
    public ushort DefaultKnifeDefIndex { get; set; }

    [JsonPropertyName("presets")]
    public Dictionary<ushort, KnifePreset> Presets { get; set; } = new();

    [JsonPropertyName("gun_presets")]
    public Dictionary<ushort, KnifePreset> GunPresets { get; set; } = new();

    [JsonPropertyName("music_kit_id")]
    public int MusicKitId { get; set; }

    [JsonPropertyName("glove")]
    public GlovePreset Glove { get; set; } = new();

    public void Normalize()
    {
        Presets ??= new Dictionary<ushort, KnifePreset>();
        GunPresets ??= new Dictionary<ushort, KnifePreset>();
        Glove ??= new GlovePreset();
        MusicKitId = Math.Clamp(MusicKitId, 0, ushort.MaxValue);
        foreach (var preset in Presets.Values.Concat(GunPresets.Values))
        {
            preset.Seed = Math.Clamp(preset.Seed, 0, 1000);
            preset.Wear = Math.Clamp(preset.Wear, 0f, 1f);
            preset.StatTrakCount = Math.Max(0, preset.StatTrakCount);
            if (preset.SouvenirEnabled) preset.StatTrakEnabled = false;
            if (preset.NameTag?.Length > 20) preset.NameTag = preset.NameTag[..20];
        }
        Glove.Seed = Math.Clamp(Glove.Seed, 0, 1000);
        Glove.Wear = Math.Clamp(Glove.Wear, 0f, 1f);
    }
}

public sealed class GlovePreset
{
    [JsonPropertyName("enabled")]
    public bool Enabled { get; set; }

    [JsonPropertyName("defindex")]
    public ushort DefIndex { get; set; }

    [JsonPropertyName("paint")]
    public int Paint { get; set; }

    [JsonPropertyName("seed")]
    public int Seed { get; set; }

    [JsonPropertyName("wear")]
    public float Wear { get; set; } = 0.01f;
}

public sealed class KnifePreset
{
    [JsonPropertyName("paint")]
    public int Paint { get; set; }

    [JsonPropertyName("seed")]
    public int Seed { get; set; }

    [JsonPropertyName("wear")]
    public float Wear { get; set; } = 0.01f;

    [JsonPropertyName("name_tag")]
    public string? NameTag { get; set; } = string.Empty;

    [JsonPropertyName("stattrak_enabled")]
    public bool StatTrakEnabled { get; set; }

    [JsonPropertyName("stattrak_count")]
    public int StatTrakCount { get; set; }

    [JsonPropertyName("souvenir_enabled")]
    public bool SouvenirEnabled { get; set; }
}

public sealed class WeaponSkinEntry
{
    public ushort WeaponDefIndex { get; init; }
    public int Paint { get; init; }
    public string Name { get; init; } = string.Empty;
    public float MinWear { get; init; }
    public float MaxWear { get; init; } = 1f;
    public bool StatTrak { get; init; }
    public bool Souvenir { get; init; }
}
