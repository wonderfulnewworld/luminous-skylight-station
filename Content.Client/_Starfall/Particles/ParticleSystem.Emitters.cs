using System.Numerics;
using Content.Shared._Starfall.Particles;
using Robust.Shared.Map;

namespace Content.Client._Starfall.Particles;

/// <summary>
/// Responsible for managing active particle emitters, including their creation, ticking, and particle emission.
/// </summary>
public sealed partial class ParticleSystem
{
    #region =^..^= Emitter Internals =^..^=

    /// <summary>
    /// Creates a new ActiveEmitter from a prototype and initial state.
    /// </summary>
    private ActiveEmitter? CreateEmitter(ParticleEffectPrototype proto, MapCoordinates coords, EntityUid? attached)
    {
        if (ResolveFrames(proto) is not { } frames) // Starlight
            return null; // Starlight

        var emitter = new ActiveEmitter
        {
            Proto = proto,
            MapCoords = coords,
            Coordinates = GetEmitterCoordinates(proto, coords, // Starlight
                TryComp(attached, out TransformComponent? xform) && xform.MapID == coords.MapId ? xform.GridUid : null), // Starlight
            AttachedEntity = attached,
            Handle = _nextHandle++,
            Curves = GetCurveCache(proto),
            ResolvedPrototypeMaxCount = proto.MaxCount ?? CalculateMaxCount(proto),
            Frames = frames.Frames, // Starlight
            Delays = frames.Delays, // Starlight
        };

        foreach (var _ in proto.Bursts)
            emitter.FiredBursts.Add(false);

        return emitter;
    }

    #region Starlight
    private EntityCoordinates GetEmitterCoordinates(ParticleEffectPrototype proto, MapCoordinates coords, EntityUid? attachedGrid = null)
    {
        if (proto.ResolvedSimulationSpace == ParticleSimulationSpace.Grid)
        {
            if (attachedGrid is { } grid)
                return _transform.ToCoordinates(grid, coords);

            if (_mapSystem.TryFindGridAt(coords, out var gridUid, out _))
                return _transform.ToCoordinates(gridUid, coords);
        }

        return _transform.ToCoordinates(coords);
    }

    private void RefreshEmitterCoordinates(ActiveEmitter emitter)
    {
        if (emitter.AttachedEntity is { } attached)
        {
            if (TryComp(attached, out TransformComponent? xform) && xform.MapID != MapId.Nullspace)
            {
                if (emitter.MapCoords.MapId != xform.MapID)
                {
                    emitter.EmitterVelocity = Vector2.Zero;
                    emitter.VelocityInitialized = false;
                }

                emitter.MapCoords = _transform.GetMapCoordinates(xform);
                emitter.Coordinates = GetEmitterCoordinates(emitter.Proto, emitter.MapCoords, xform.GridUid);
                return;
            }

            emitter.Exhausted = true;
            emitter.AttachedEntity = null;
        }

        if (Deleted(emitter.Coordinates.EntityId))
        {
            // Particles left on other grids or maps can still finish their lifetimes.
            emitter.Exhausted = true;
            return;
        }

        emitter.MapCoords = _transform.ToMapCoordinates(emitter.Coordinates);
        if (emitter.MapCoords.MapId == MapId.Nullspace)
            emitter.Exhausted = true;
    }

    private void UpdateEmitterVelocity(ActiveEmitter emitter, float elapsed)
    {
        var position = emitter.MapCoords.Position;
        if (emitter.VelocityInitialized && elapsed > 0f)
            emitter.EmitterVelocity = (position - emitter.PreviousPosition) / elapsed;

        emitter.PreviousPosition = position;
        emitter.VelocityInitialized = true;
    }
    #endregion

    private void TickEmitter(ActiveEmitter emitter, float dt, float elapsed, float eyeAngle) // Starlight
    {
        var proto = emitter.Proto;
        UpdateEmitterVelocity(emitter, elapsed); // Starlight
        UpdateEmitterAngle(emitter, eyeAngle); // Starlight

        // Resolve overridable scalars once per tick
        // ᓚᘏᗢ <( look how pretty the formatting is :)
        var ovr          = emitter.Overrides;
        var drag         = ovr?.Drag          ?? proto.Drag;
        var constForce   = ovr?.ConstantForce ?? proto.ConstantForce;
        var termSpeed    = ovr?.TerminalSpeed ?? proto.TerminalSpeed;
        var gravity      = ovr?.Gravity       ?? proto.Gravity;
        var noiseStr     = ovr?.NoiseStrength ?? proto.NoiseStrength;
        var noiseFreq    = ovr?.NoiseFrequency ?? proto.NoiseFrequency;
        var duration     = ovr?.Duration      ?? proto.Duration;
        var emissionRate = ovr?.EmissionRate  ?? proto.EmissionRate;

        if (proto.RotateWithEmitter && constForce != Vector2.Zero && emitter.AttachedEntity.HasValue)
        {
            var rotation = emitter.AttachmentRotation - emitter.CoordinateRotation; // Starlight
            constForce = RotateVector(rotation.RotateVec(constForce), eyeAngle); // Starlight
        }

        // Precompute per-tick constants for SimulateParticle to avoid recomputing per particle.
        var dragMul     = drag > 0f ? MathF.Exp(-drag * dt) : 1f;
        var termSpeedSq = termSpeed > 0f ? termSpeed * termSpeed : float.MaxValue;

        emitter.Age += TimeSpan.FromSeconds(elapsed); // Starlight

        // RSI animation
        if (emitter.Delays.Length > 0 && emitter.Frames.Length > 0)
        {
            emitter.AnimTimer += elapsed; // Starlight
            while (emitter.AnimTimer >= emitter.Delays[emitter.AnimFrame])
            {
                var delay = emitter.Delays[emitter.AnimFrame];
                if (delay <= 0f)
                    break;
                emitter.AnimTimer -= delay;
                emitter.AnimFrame = (emitter.AnimFrame + 1) % emitter.Frames.Length;
            }
        }

        for (var i = emitter.LiveParticles.Count - 1; i >= 0; i--)
        {
            var p = emitter.LiveParticles[i];
            p.Age += elapsed; // Starlight
            if (p.Age >= p.Lifetime)
            {
                KillParticle(emitter, i, eyeAngle); // Starlight
                continue;
            }

            p.UpdateCurveSample(); // Starlight
            SimulateParticle(p, dt, dragMul, constForce, termSpeed, termSpeedSq, gravity, noiseStr, noiseFreq, emitter.Curves);
        }

        EmitTimedBursts(emitter, duration, eyeAngle); // Starlight

        // Continuous emission
        if (!emitter.Exhausted && !proto.Burst)
        {
            var qualityMult = GetQualityMultiplier(proto);
            var scaledMax = GetScaledMaxCount(emitter, ResolveMaxCount(emitter), qualityMult);
            var available = _globalBudget - _liveParticleCount;
            var canEmit = Math.Min(scaledMax - emitter.LiveCount, available);
            if (canEmit > 0)
            {
                // EmissionOverTime rate multiplier
                var emissionMult = 1f;
                if (emitter.Curves.Emission is { } emissionCurve)
                {
                    var t = duration > TimeSpan.Zero // Starlight
                        ? Math.Clamp((float)(emitter.Age / duration), 0f, 1f) // Starlight
                        : Math.Clamp((float)emitter.Age.TotalSeconds, 0f, 1f);
                    emissionMult = ParticleCurveCache.Sample(emissionCurve, t);
                }

                emitter.EmitAccum += emissionRate * emissionMult * elapsed * emitter.Intensity; // Starlight
                var toEmit = (int)emitter.EmitAccum;
                emitter.EmitAccum -= toEmit;
                toEmit = Math.Min(toEmit, canEmit);

                for (var i = 0; i < toEmit; i++)
                    EmitParticle(emitter, eyeAngle);
            }
        }
    }

    #region Starlight
    // Timed bursts due by the cutoff still fire if a frame crosses it.
    private void EmitTimedBursts(ActiveEmitter emitter, TimeSpan duration, float eyeAngle)
    {
        if (emitter.Exhausted)
            return;

        var expired = duration > TimeSpan.Zero && emitter.Age >= duration;
        var cutoff = expired ? duration : emitter.Age;
        var hasPendingBurst = false;
        var proto = emitter.Proto;
        for (var i = 0; i < proto.Bursts.Count; i++)
        {
            if (emitter.FiredBursts[i])
                continue;

            var burst = proto.Bursts[i];
            if (burst.Time > cutoff)
            {
                hasPendingBurst = true;
                continue;
            }

            var qualityMult = GetQualityMultiplier(proto);
            var scaledMax = GetScaledMaxCount(emitter, ResolveMaxCount(emitter), qualityMult);
            var toEmit = Math.Ceiling(burst.Count * qualityMult * emitter.Intensity);
            for (var j = 0; j < toEmit && _liveParticleCount < _globalBudget && emitter.LiveCount < scaledMax; j++)
                EmitParticle(emitter, eyeAngle);

            emitter.FiredBursts[i] = true;
        }

        // Burst effects emit once immediately and can also have scheduled bursts.
        emitter.Exhausted = expired || (proto.Burst && !hasPendingBurst);
    }
    #endregion

    private void BurstEmit(ActiveEmitter emitter, float eyeAngle) // Starlight
    {
        var proto = emitter.Proto;
        var qualityMultiplier = GetQualityMultiplier(proto);
        var requestedMax = ResolveMaxCount(emitter);
        var count = GetScaledMaxCount(emitter, requestedMax, qualityMultiplier);
        for (var i = 0; i < count && _liveParticleCount < _globalBudget; i++)
            EmitParticle(emitter, eyeAngle);
    }

    private void EmitParticle(ActiveEmitter emitter, float eyeAngle)
    {
        var proto = emitter.Proto;

        ParticleData p;
        if (emitter.FreePool.TryDequeue(out var pooled))
        {
            p = pooled;
            p.Reset();
        }
        else
        {
            p = new ParticleData();
        }

        // Resolve spawn time overridable fields
        _liveParticleCount++;
        var ovr = emitter.Overrides;
        var lifetime        = (float)(ovr?.Lifetime         ?? proto.Lifetime).TotalSeconds;
        var lifetimeVar     = (float)(ovr?.LifetimeVariance  ?? proto.LifetimeVariance).TotalSeconds;
        var spreadAngle     = (float)(ovr?.SpreadAngle?.Theta     ?? proto.SpreadAngle.Theta);
        var speed0          = ovr?.Speed             ?? proto.Speed;
        var speedVar        = ovr?.SpeedVariance     ?? proto.SpeedVariance;
        var sizeVar         = ovr?.SizeVariance      ?? proto.SizeVariance;
        var inheritVel      = ovr?.InheritVelocity   ?? proto.InheritVelocity;
        var startRot        = (float)(ovr?.StartRotation?.Theta         ?? proto.StartRotation.Theta);
        var startRotVar     = (float)(ovr?.StartRotationVariance?.Theta ?? proto.StartRotationVariance.Theta);
        var rotSpeed        = (float)(ovr?.RotationSpeed?.Theta         ?? proto.RotationSpeed.Theta);
        var rotSpeedVar     = (float)(ovr?.RotationSpeedVariance?.Theta ?? proto.RotationSpeedVariance.Theta);

        p.Lifetime = MathF.Max(lifetime + _random.NextFloat(-lifetimeVar, lifetimeVar), 0.05f);

        var spreadHalf = spreadAngle * 0.5f;
        var angle = emitter.EffectiveEmitAngle + _random.NextFloat(-spreadHalf, spreadHalf);

        var speed = speed0 + _random.NextFloat(-speedVar, speedVar);
        speed = Math.Max(speed, 0f);

        p.Velocity = new Vector2(MathF.Sin(angle), MathF.Cos(angle)) * speed;
        p.LocalOffset = SampleEmissionShape(proto.Shape);

        #region Starlight
        p.SimulationSpace = proto.ResolvedSimulationSpace;
        switch (p.SimulationSpace)
        {
            case ParticleSimulationSpace.Local:
                p.LocalOffset += RotateVector(emitter.WorldSpawnOffset, eyeAngle);
                break;
            case ParticleSimulationSpace.Map:
                p.SpawnMapCoordinates = emitter.MapCoords.Offset(emitter.WorldSpawnOffset);
                break;
            case ParticleSimulationSpace.Grid:
                p.SpawnCoordinates = emitter.ParticleSpawnCoordinates;
                break;
        }
        #endregion

        if (inheritVel != 0f && emitter.EmitterVelocity != Vector2.Zero)
        {
            var inherited = (-emitter.CoordinateRotation).RotateVec(emitter.EmitterVelocity * inheritVel); // Starlight
            p.Velocity += RotateVector(inherited, eyeAngle); // Starlight
        }

        p.SpawnSpeed = speed;
        p.SpawnIntensity = emitter.Intensity;

        // SizeVariance
        if (sizeVar > 0f)
            p.SizeMultiplier = 1f + _random.NextFloat(-sizeVar, sizeVar);
        else
            p.SizeMultiplier = 1f;

        p.Rotation = startRot + _random.NextFloat(-startRotVar, startRotVar);
        p.RotationSpeed = rotSpeed + _random.NextFloat(-rotSpeedVar, rotSpeedVar);

        // Unique noise offset so each particle gets different turbulence
        p.NoiseOffset = new Vector2(_random.NextFloat(-100f, 100f), _random.NextFloat(-100f, 100f));

        emitter.LiveParticles.Add(p);

        QueueSubEmitter(proto.SubEmitterOnSpawn, emitter, p, eyeAngle); // Starlight
    }

    #endregion
    private void RemoveEmitterAt(int index)
    {
        var emitter = _emitters[index];
        _emittersByHandle.Remove(emitter.Handle);
        _emitters.RemoveAt(index);
    }
    private float GetQualityMultiplier(ParticleEffectPrototype prototype)
    {
        if (prototype.IgnoreQualitySettings)
            return 1f;

        return QualityMultipliers[Math.Clamp(_quality, 0, QualityMultipliers.Length - 1)];
    }

    private int GetScaledMaxCount(ActiveEmitter emitter, int requestedMax, float qualityMultiplier)
    {
        var effectiveMax = emitter.Proto.IgnoreQualitySettings && _quality < 3
            ? Math.Min(requestedMax, IgnoreQualityMaxParticles)
            : requestedMax;
        var scaled = Math.Min(effectiveMax, HardMaxParticles) * qualityMultiplier * Math.Max(emitter.Intensity, 0f); // Starlight
        return (int)Math.Ceiling(Math.Min(scaled, HardMaxParticles)); // Starlight
    }

    private static int ResolveMaxCount(ActiveEmitter emitter) => emitter.Overrides?.MaxCount ?? emitter.ResolvedPrototypeMaxCount;

    private static int CalculateMaxCount(ParticleEffectPrototype prototype, ParticleRuntimeOverrides? overrides = null) // Starlight
    {
        if (prototype.Burst)
            return DefaultBurstMaxCount;

        var lifetime = Math.Max(
            (overrides?.Lifetime ?? prototype.Lifetime).TotalSeconds + // Starlight
            Math.Abs((overrides?.LifetimeVariance ?? prototype.LifetimeVariance).TotalSeconds), // Starlight
            0.05);

        var peakEmissionMultiplier = prototype.EmissionOverTime.Count == 0 ? 1f : 0f;
        foreach (var key in prototype.EmissionOverTime)
            peakEmissionMultiplier = Math.Max(peakEmissionMultiplier, key.Value);

        var continuousCount = Math.Ceiling(
            Math.Max(overrides?.EmissionRate ?? prototype.EmissionRate, 0f) * peakEmissionMultiplier * lifetime); // Starlight

        // Timed bursts can overlap both continuous particles and one another. Adding them all is
        // intentionally conservative; the global budget and hard ceiling still get the final say.
        long burstCount = 0;
        foreach (var burst in prototype.Bursts)
            burstCount += Math.Max(burst.Count, 0);

        return (int)Math.Clamp(continuousCount + burstCount, 1d, AutomaticMaxCount); // Starlight
    }

    #region Starlight
    // Resolve directional rotation and targets in the space the new particles will occupy.
    private void UpdateEmitterAngle(ActiveEmitter emitter, float eyeAngle)
    {
        var proto = emitter.Proto;
        TryComp(emitter.AttachedEntity, out TransformComponent? attachment);
        emitter.AttachmentRotation = proto.RotateWithEmitter && attachment != null
            ? _transform.GetWorldRotation(attachment)
            : Angle.Zero;

        var offset = emitter.Overrides?.SpawnOffset ?? emitter.SpawnOffset;
        emitter.WorldSpawnOffset = emitter.AttachmentRotation.RotateVec(offset);
        emitter.CoordinateRotation = Angle.Zero;
        if (proto.ResolvedSimulationSpace == ParticleSimulationSpace.Grid)
        {
            // Keep attached nozzles on their grid even if the offset extends beyond its tiles.
            var attachedGrid = attachment is not null && attachment.MapID == emitter.MapCoords.MapId
                ? attachment.GridUid
                : null;
            emitter.ParticleSpawnCoordinates = attachedGrid.HasValue && offset == default
                ? emitter.Coordinates
                : GetEmitterCoordinates(proto, emitter.MapCoords.Offset(emitter.WorldSpawnOffset), attachedGrid);
            if (TryComp(emitter.ParticleSpawnCoordinates.EntityId, out TransformComponent? parent))
                emitter.CoordinateRotation = _transform.GetWorldRotation(parent);
        }

        var targetPosition = emitter.TargetPosition;
        if (emitter.TargetEntity is { } target)
        {
            if (!TryComp(target, out TransformComponent? xform))
                emitter.TargetEntity = null;
            else if (xform.MapID == emitter.MapCoords.MapId)
                targetPosition = _transform.GetWorldPosition(xform);
        }

        if (targetPosition is { } position)
        {
            var direction = position - emitter.MapCoords.Position;
            if (direction.LengthSquared() > 0.0001f)
                emitter.LastAimDirection = direction;
        }

        if (emitter.LastAimDirection is { } aimDirection)
        {
            var direction = RotateVector((-emitter.CoordinateRotation).RotateVec(aimDirection), eyeAngle);
            emitter.EffectiveEmitAngle = MathF.Atan2(direction.X, direction.Y);
            return;
        }

        var baseAngle = emitter.Overrides?.EmitAngle ?? emitter.Proto.EmitAngle;
        emitter.EffectiveEmitAngle = (float)baseAngle.Theta;
        if (emitter.Proto.RotateWithEmitter && emitter.AttachedEntity.HasValue)
        {
            var rotation = emitter.AttachmentRotation - emitter.CoordinateRotation;
            var direction = RotateVector(rotation.RotateVec(Vector2.UnitY), eyeAngle);
            emitter.EffectiveEmitAngle += MathF.Atan2(direction.X, direction.Y);
        }
    }
    #endregion
}
