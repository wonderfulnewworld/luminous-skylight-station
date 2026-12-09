using Content.Shared._Starfall.Particles;
using Robust.Client.Graphics;
using Robust.Client.ResourceManagement;
using Robust.Shared.Graphics.RSI;
using Robust.Shared.Prototypes;
using Robust.Shared.Serialization.TypeSerializers.Implementations;
using Robust.Shared.Utility;

namespace Content.Client._Starfall.Particles;

/// <summary>
/// Checks if the particle effect prototype is valid for spawning and resolves sprite frames for particle effects.
/// </summary>
public sealed partial class ParticleSystem
{
    private bool ValidatePrototypeForSpawn(ParticleEffectPrototype prototype)
    {
        string? error = null;

        if (prototype.MaxCount <= 0)
            error = $"maxCount must be greater than zero (got {prototype.MaxCount})";
        else if (!float.IsFinite(prototype.ParticleSize) || prototype.ParticleSize < 0f) // Starlight
            error = $"particleSize must be finite and non-negative (got {prototype.ParticleSize})"; // Starlight
        else if (prototype.Lifetime <= TimeSpan.Zero)
            error = $"lifetime must be greater than zero (got {prototype.Lifetime})";
        #region Starlight
        else if (!float.IsFinite(prototype.EmissionRate) || prototype.EmissionRate < 0f)
            error = $"emissionRate must be finite and non-negative (got {prototype.EmissionRate})";
        else if (prototype.LifetimeVariance < TimeSpan.Zero)
            error = "lifetimeVariance cannot be negative";
        else if (prototype.Duration < TimeSpan.Zero)
            error = "duration cannot be negative";
        else if (prototype.Bursts.Exists(burst => burst.Time < TimeSpan.Zero || burst.Count <= 0))
            error = "timed bursts need a non-negative time and a positive count";
        else if (!IsValidSubEmitter(prototype, prototype.SubEmitterOnSpawn) ||
            !IsValidSubEmitter(prototype, prototype.SubEmitterOnDeath))
            error = "a sub-emitter must reference a different particle effect that stops on its own";
        #endregion
        else if (!IsCurveValid(prototype.ColorOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.AlphaOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.SizeOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.SpeedOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.ForceOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.VelocityOverLifetime, static key => key.Time) ||
                    !IsCurveValid(prototype.EmissionOverTime, static key => key.Time))
            error = "curve keys must be sorted and have times between 0 and 1";

        if (error == null)
            return true;

        if (_invalidPrototypeWarnings.Add(prototype.ID))
            Log.Error($"Particle effect '{prototype.ID}' is invalid: {error}.");
        return false;
    }

    private static bool IsCurveValid<T>(IReadOnlyList<T> curve, Func<T, float> getTime)
    {
        var previous = 0f;
        for (var i = 0; i < curve.Count; i++)
        {
            var time = getTime(curve[i]);
            if (!float.IsFinite(time) || time < previous || time > 1f) // Starlight
                return false;
            previous = time;
        }

        return true;
    }

    #region Starlight
    internal static bool RunsUntilStopped(ParticleEffectPrototype prototype) => !prototype.Burst && prototype.Duration == TimeSpan.Zero;

    private bool IsValidSubEmitter(ParticleEffectPrototype parent, ProtoId<ParticleEffectPrototype>? id)
        => id is not { } child || (child.Id != parent.ID &&
            _protoManager.TryIndex(child, out var prototype) && !RunsUntilStopped(prototype));
    #endregion

    private void OnPrototypesReloaded(PrototypesReloadedEventArgs args)
    {
        if (args.WasModified<ShaderPrototype>())
            _overlay.ClearShaderCache();

        if (!args.TryGetModified<ParticleEffectPrototype>(out var modified))
            return;

        foreach (var id in modified)
        {
            _frameCache.Remove(id);
            _curveCache.Remove(id);
            _frameResolveFailures.Remove(id);
            _invalidPrototypeWarnings.Remove(id);
        }

        foreach (var emitter in _emitters)
        {
            if (!modified.Contains(emitter.Proto.ID))
                continue;

            if (!_protoManager.TryIndex<ParticleEffectPrototype>(emitter.Proto.ID, out var prototype))
            {
                // Let already-spawned particles finish, but do not keep emitting from a prototype
                // that vanished underneath us. Hot reload is spooky enough without ghost emitters. =^..^=
                emitter.Exhausted = true;
                continue;
            }

            if (!ValidatePrototypeForSpawn(prototype) || ResolveFrames(prototype) is not { } frames) // Starlight, Keep the old frames and curves if reload cannot resolve the new sprite.
            {
                emitter.Exhausted = true;
                continue;
            }

            if (emitter.AttachedEntity == null && emitter.Proto.ResolvedSimulationSpace != prototype.ResolvedSimulationSpace) // Starlight
                emitter.Coordinates = GetEmitterCoordinates(prototype, emitter.MapCoords); // Starlight

            emitter.Proto = prototype;
            emitter.ResolvedPrototypeMaxCount = prototype.MaxCount ?? CalculateMaxCount(prototype, emitter.Overrides); // Starlight
            emitter.Curves = GetCurveCache(prototype);
            emitter.Frames = frames.Frames; // Starlight
            emitter.Delays = frames.Delays; // Starlight
            emitter.AnimFrame = 0;
            emitter.AnimTimer = 0f;

            while (emitter.FiredBursts.Count < prototype.Bursts.Count)
                emitter.FiredBursts.Add(false);
            if (emitter.FiredBursts.Count > prototype.Bursts.Count)
                emitter.FiredBursts.RemoveRange(prototype.Bursts.Count, emitter.FiredBursts.Count - prototype.Bursts.Count);
        }
    }

    private (Texture[] Frames, float[] Delays)? ResolveFrames(ParticleEffectPrototype prototype)
    {
        var protoId = prototype.ID; // Starlight
        if (_frameCache.TryGetValue(protoId, out var cached))
            return cached; // Starlight

        if (_frameResolveFailures.Contains(protoId))
            return null;

        Texture[] frames;
        float[] delays = [];

        switch (prototype.Sprite) // Starlight
        {
            case SpriteSpecifier.Rsi rsi:
            {
                RSI? resource;
                try
                {
                    var path = rsi.RsiPath.IsRooted
                        ? rsi.RsiPath
                        : SpriteSpecifierSerializer.TextureRoot / rsi.RsiPath;
                    resource = _resourceCache.GetResource<RSIResource>(path, useFallback: false).RSI; // Starlight
                }
                catch (Exception exception)
                {
                    MarkFrameResolutionFailed(protoId, exception.Message);
                    return null; // Starlight
                }

                if (!resource.TryGetState(rsi.RsiState, out var state))
                {
                    MarkFrameResolutionFailed(protoId, $"RSI state '{rsi.RsiState}' does not exist");
                    return null; // Starlight
                }

                frames = state.GetFrames(RsiDirection.South);
                delays = state.GetDelays();
                break;
            }
            case SpriteSpecifier.Texture tex:
            {
                try
                {
                    var path = tex.TexturePath.IsRooted ? tex.TexturePath // Starlight
                        : SpriteSpecifierSerializer.TextureRoot / tex.TexturePath; // Starlight
                    frames = [_resourceCache.GetResource<TextureResource>(path, useFallback: false).Texture]; // Starlight
                }
                catch (Exception exception)
                {
                    MarkFrameResolutionFailed(protoId, exception.Message);
                    return null; // Starlight
                }
                break;
            }
            default:
                MarkFrameResolutionFailed(protoId, $"unsupported sprite specifier '{prototype.Sprite?.GetType().Name ?? "missing"}'"); // Starlight
                return null; // Starlight
        }

        return _frameCache[protoId] = (frames, delays); // Starlight
    }

    private void MarkFrameResolutionFailed(string prototype, string reason)
    {
        if (_frameResolveFailures.Add(prototype))
            Log.Warning($"Particle effect '{prototype}' could not resolve its sprite: {reason}");
    }
}
