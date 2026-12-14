using System;
using System.Collections.Generic;
using System.Linq;
using BotControllerApi;
using CounterStrikeSharp.API;
using CounterStrikeSharp.API.Core;
using CounterStrikeSharp.API.Modules.Utils;

namespace NadeSystem;

public partial class NadeSystemPlugin
{
    private sealed class DodgeState
    {
        public required int Slot;
        public required uint Pawn;
        public required float OriginalPitch;
        public required float OriginalYaw;
        public required float TurnPitch;
        public required float TurnYaw;
        public required float RestoreAt;
    }

    // Tracks airborne flashbang projectiles for realistic, non-OP human-like flash dodging.
    private readonly Dictionary<uint, float> _trackedFlashes = new();
    private readonly Dictionary<(uint Flash, int Slot), float> _flashFirstSeen = new();
    private readonly HashSet<(uint Flash, int Slot)> _flashDecided = new();
    private readonly Dictionary<int, DodgeState> _activeDodges = new();
    private int _antiFlashTick;

    private void RegisterAntiFlash()
    {
        RegisterListener<Listeners.OnEntitySpawned>(OnAntiFlashEntitySpawned);
        RegisterListener<Listeners.OnTick>(TickAntiFlash);
        RegisterListener<Listeners.OnMapEnd>(() => ClearAntiFlash(restoreView: false));
        RegisterListener<Listeners.OnMapStart>(_ => ClearAntiFlash(restoreView: false));
        RegisterEventHandler<EventRoundStart>((_, _) => { ClearAntiFlash(); return HookResult.Continue; });
        RegisterEventHandler<EventRoundEnd>((_, _) => { ClearAntiFlash(); return HookResult.Continue; });
    }

    private void ClearAntiFlash(bool restoreView = true)
    {
        foreach (var d in _activeDodges.Values.ToArray()) EndDodge(d, restoreView);
        _activeDodges.Clear();
        _trackedFlashes.Clear();
        _flashFirstSeen.Clear();
        _flashDecided.Clear();
    }

    private void OnAntiFlashEntitySpawned(CEntityInstance entity)
    {
        if (!motionWorldActive || _roundOver || !entity.IsValid) return;
        if (entity.DesignerName == "flashbang_projectile")
            _trackedFlashes[entity.EntityHandle.Raw] = Server.CurrentTime;
    }

    private void EndDodge(DodgeState d, bool restoreView = true)
    {
        _activeDodges.Remove(d.Slot);
        if (restoreView && motionWorldActive)
        {
            var bot = Utilities.GetPlayerFromSlot(d.Slot);
            var pawn = bot?.PlayerPawn.Value;
            if (bot is { IsValid: true, IsBot: true, PawnIsAlive: true, HasBeenControlledByPlayerThisRound: false }
                && pawn is { IsValid: true } && pawn.EntityHandle.Raw == d.Pawn)
            {
                SetThrowView(pawn, d.OriginalPitch, d.OriginalYaw);
            }
        }
        motionApi?.Unlock(d.Slot, LockKind.Aim);
    }

    private void TickAntiFlash()
    {
        if (!motionWorldActive || _roundOver) return;
        float now = Server.CurrentTime;

        // Maintain or finish active flash turns every tick.
        if (_activeDodges.Count > 0)
        {
            foreach (var d in _activeDodges.Values.ToArray())
            {
                var bot = Utilities.GetPlayerFromSlot(d.Slot);
                var pawn = bot?.PlayerPawn.Value;
                if (bot is not { IsValid: true, IsBot: true, PawnIsAlive: true, HasBeenControlledByPlayerThisRound: false }
                    || pawn is not { IsValid: true } || pawn.EntityHandle.Raw != d.Pawn
                    || now >= d.RestoreAt || TookDamageRecently(bot, 0.25f) || pawn.Bot?.IsAttacking == true)
                {
                    EndDodge(d);
                    continue;
                }
                SetThrowView(pawn, d.TurnPitch, d.TurnYaw);
            }
        }

        if (_trackedFlashes.Count == 0 || (++_antiFlashTick & 3) != 0) return;

        motionApi ??= motionCapability.Get();
        if (motionApi == null) return;

        var bots = Utilities.FindAllEntitiesByDesignerName<CCSPlayerController>("cs_player_controller")
            .Where(b => b.IsValid && b.IsBot && b.PawnIsAlive && !b.HasBeenControlledByPlayerThisRound && b.TeamNum is 2 or 3)
            .ToList();

        foreach (var kv in _trackedFlashes.ToArray())
        {
            uint handle = kv.Key;
            float spawnTime = kv.Value;
            float age = now - spawnTime;
            var flash = new CHandle<CFlashbangProjectile>(handle).Value;

            if (flash == null || !flash.IsValid || flash.AbsOrigin == null || age > 1.85f)
            {
                _trackedFlashes.Remove(handle);
                foreach (var k in _flashFirstSeen.Keys.Where(x => x.Flash == handle).ToArray()) _flashFirstSeen.Remove(k);
                foreach (var k in _flashDecided.Where(x => x.Flash == handle).ToArray()) _flashDecided.Remove(k);
                continue;
            }

            // Real humans need time to spot an airborne flash; pop-flashes (<0.55s) cannot be dodged.
            if (age < 0.55f) continue;

            var fPos = flash.AbsOrigin;
            var fVec = new Vec3 { X = fPos.X, Y = fPos.Y, Z = fPos.Z };

            foreach (var bot in bots)
            {
                int slot = bot.Slot;
                if (_activeDodges.ContainsKey(slot) || motions.ContainsKey(slot)) continue;
                var key = (handle, slot);
                if (_flashDecided.Contains(key)) continue;

                var pawn = bot.PlayerPawn.Value;
                if (pawn?.AbsOrigin == null || pawn.EyeAngles == null || pawn.IsDefusing) continue;
                if (pawn.BlindUntilTime > now) continue;
                if (motionApi.IsLocked(slot, LockKind.All) || motionApi.IsLocked(slot, LockKind.Aim)) continue;

                float eyeX = pawn.AbsOrigin.X, eyeY = pawn.AbsOrigin.Y, eyeZ = pawn.AbsOrigin.Z + 64f;
                float dx = fPos.X - eyeX, dy = fPos.Y - eyeY, dz = fPos.Z - eyeZ;
                float dist2 = dx * dx + dy * dy + dz * dz;
                if (dist2 > 1150f * 1150f || dist2 < 20f * 20f) continue;

                // Must be within bot's forward ~116° FOV and visible (no wall between).
                float yawToFlash = MathF.Atan2(dy, dx) * 180f / MathF.PI;
                float deltaYaw = MathF.Abs(((yawToFlash - pawn.EyeAngles.Y + 540f) % 360f) - 180f);
                if (deltaYaw > 58f) continue;
                if (!FlashHasLoS(fVec, eyeX, eyeY, eyeZ)) continue;

                if (!_flashFirstSeen.TryGetValue(key, out float firstSeen))
                {
                    _flashFirstSeen[key] = now;
                    continue;
                }

                // Require ~0.30s real human reaction time AND wait until close to detonation (age >= 0.92s).
                if (now - firstSeen < 0.30f || age < 0.92f) continue;

                _flashDecided.Add(key);

                // Calibrated human dodge chance: ~42% normally, drops to 12% if actively shooting/dueling.
                float chance = FiredRecently(bot, 0.7f) ? 0.12f : 0.42f;
                if (Random.Shared.NextDouble() >= chance) continue;

                if (!motionApi.Lock(slot, LockKind.Aim)) continue;

                // Turn 135-155 deg away from the flash with natural jitter, hold ~0.46s, then snap back.
                float dir = Random.Shared.Next(2) == 0 ? 1f : -1f;
                float turnAmount = 135f + (float)Random.Shared.NextDouble() * 20f;
                float origPitch = pawn.EyeAngles.X;
                float origYaw = pawn.EyeAngles.Y;
                float turnYaw = ((origYaw + dir * turnAmount + 540f) % 360f) - 180f;
                float turnPitch = Math.Clamp(origPitch + 12f, -40f, 45f);

                _activeDodges[slot] = new DodgeState
                {
                    Slot = slot,
                    Pawn = pawn.EntityHandle.Raw,
                    OriginalPitch = origPitch,
                    OriginalYaw = origYaw,
                    TurnPitch = turnPitch,
                    TurnYaw = turnYaw,
                    RestoreAt = now + 0.44f + (float)Random.Shared.NextDouble() * 0.10f
                };
                SetThrowView(pawn, turnPitch, turnYaw);
            }
        }
    }
}
