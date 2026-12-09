using System.Numerics;
using Content.Shared._Starfall.Particles;
using Robust.Shared.Map;
using Robust.Shared.Prototypes;

namespace Content.Client._Starfall.Particles;

/// <summary>
/// Simulates particle motion and handles particle lifecycle management.
/// </summary>
public sealed partial class ParticleSystem
{
    #region =^..^= Particle Simulation =^..^=
    private static Vector2 RotateVector(Vector2 vector, float radians)
    {
        var cos = MathF.Cos(radians);
        var sin = MathF.Sin(radians);
        return new Vector2(
            (vector.X * cos) - (vector.Y * sin),
            (vector.X * sin) + (vector.Y * cos));
    }
    private static void SimulateParticle(
        ParticleData p,
        float dt,
        float dragMul,
        Vector2 constForce,
        float termSpeed,
        float termSpeedSq,
        float gravity,
        float noiseStr,
        float noiseFreq,
        ParticleCurveCache curves)
    {
        var ageRatio = p.AgeRatio;

        // Drag: dragMul is MathF.Exp(-drag * dt) precomputed per tick
        if (dragMul < 1f)
            p.Velocity *= dragMul;

        // ConstantForce
        if (constForce != Vector2.Zero)
            p.Velocity += constForce * dt;

        // ForceOverLifetime
        if (curves.Force is { } forceCurve)
            p.Velocity += ParticleCurveCache.Sample(forceCurve, p.CurveIndex, p.CurveLerp) * dt;

        // SpeedOverLifetime: rescale velocity magnitude to the curve-defined speed
        if (curves.Speed is { } speedCurve)
        {
            var curveSpeed = ParticleCurveCache.Sample(speedCurve, p.CurveIndex, p.CurveLerp) * p.SpawnSpeed;
            var currentSpeed = p.Velocity.Length();
            if (currentSpeed > 0f)
                p.Velocity = p.Velocity / currentSpeed * curveSpeed;
        }

        // Terminal speed cap: termSpeedSq is termSpeed*termSpeed precomputed per tick
        if (termSpeedSq < float.MaxValue)
        {
            var speedSq = p.Velocity.LengthSquared();
            if (speedSq > termSpeedSq)
                p.Velocity *= termSpeed / MathF.Sqrt(speedSq);
        }

        // Advance position
        p.LocalOffset += p.Velocity * dt;

        // VelocityOverLifetime: positional nudge (does not modify velocity)
        if (curves.Velocity is { } velocityCurve)
            p.LocalOffset += ParticleCurveCache.Sample(velocityCurve, p.CurveIndex, p.CurveLerp) * dt;

        // Gravity
        if (gravity != 0f)
            p.LocalOffset.Y += -gravity * dt * ageRatio;

        // Noise
        if (noiseStr > 0f)
        {
            var noiseTime = p.Age * noiseFreq;
            var nx = ValueNoise(p.NoiseOffset.X + noiseTime, p.NoiseOffset.Y);
            var ny = ValueNoise(p.NoiseOffset.X, p.NoiseOffset.Y + noiseTime);
            p.LocalOffset += new Vector2(nx, ny) * noiseStr * dt;
        }

        // SPIN!!!!
        if (p.RotationSpeed != 0f)
            p.Rotation += p.RotationSpeed * dt;
    }

    private MapCoordinates GetParticleMapCoordinates(ParticleData particle, ActiveEmitter emitter, float eyeAngle) => GetParticleMapCoordinates(particle, emitter, RotateVector(particle.LocalOffset, -eyeAngle)); // Starlight

    #region Starlight
    private MapCoordinates GetParticleMapCoordinates(ParticleData particle, ActiveEmitter emitter, Vector2 offset)
    {
        switch (particle.SimulationSpace)
        {
            case ParticleSimulationSpace.Map:
                return particle.SpawnMapCoordinates.Offset(offset);
            case ParticleSimulationSpace.Grid:
                var coordinates = particle.SpawnCoordinates;
                return Deleted(coordinates.EntityId)
                    ? MapCoordinates.Nullspace
                    : _transform.ToMapCoordinates(coordinates.Offset(offset));
            default:
                return emitter.MapCoords.Offset(offset);
        }
    }

    // Use the same quad bounds for visibility checks and rendering.
    internal static float GetParticleHalfSize(ParticleData particle, ActiveEmitter emitter, float baseHalfSize)
    {
        var halfSize = baseHalfSize * particle.SpawnIntensity * particle.SizeMultiplier;
        if (emitter.Curves.Size is { } sizeCurve)
            halfSize *= ParticleCurveCache.Sample(sizeCurve, particle.CurveIndex, particle.CurveLerp);
        return halfSize;
    }

    internal static float GetParticleStretch(float stretchFactor, float speed)
        => stretchFactor > 0f && speed > 0.001f ? 1f + (speed * stretchFactor) : 1f;

    internal static float GetParticleCullRadius(float halfSize, float stretch) => MathF.Abs(halfSize) * (1f + stretch);

    private void QueueSubEmitter(ProtoId<ParticleEffectPrototype>? id, ActiveEmitter emitter, ParticleData particle, float eyeAngle)
    {
        if (id is not { } effect)
            return;

        var coordinates = GetParticleMapCoordinates(particle, emitter, eyeAngle);
        if (coordinates.MapId != MapId.Nullspace)
            _pendingSubEmitters.Add((effect, coordinates, emitter.SubEmitterDepth + 1));
    }

    /// <summary>Ages off-screen particles and processes discrete bursts without running movement or continuous emission.</summary>
    private void AgeOffScreenParticles(ActiveEmitter emitter, float elapsed, float eyeAngle)
    {
        UpdateEmitterVelocity(emitter, elapsed);
        emitter.Age += TimeSpan.FromSeconds(elapsed);

        for (var i = emitter.LiveParticles.Count - 1; i >= 0; i--)
        {
            var p = emitter.LiveParticles[i];
            p.Age += elapsed;
            if (p.Age >= p.Lifetime)
                KillParticle(emitter, i, eyeAngle);
            else
                p.UpdateCurveSample();
        }

        if (!emitter.Exhausted && emitter.Proto.Bursts.Count != 0)
            UpdateEmitterAngle(emitter, eyeAngle);

        var duration = emitter.Overrides?.Duration ?? emitter.Proto.Duration;
        EmitTimedBursts(emitter, duration, eyeAngle);
    }
    #endregion

    /// <summary>
    /// Removes one live particle and returns it to the emitter-local pool.
    /// All particle death paths go through here so the global budget cannot quietly drift. =^..^=
    /// </summary>
    private void KillParticle(ActiveEmitter emitter, int index, float eyeAngle) // Starlight
    {
        var particle = emitter.LiveParticles[index];
        QueueSubEmitter(emitter.Proto.SubEmitterOnDeath, emitter, particle, eyeAngle); // Starlight
        var last = emitter.LiveParticles.Count - 1;
        if (index != last)
            emitter.LiveParticles[index] = emitter.LiveParticles[last];
        emitter.LiveParticles.RemoveAt(last);
        emitter.FreePool.Enqueue(particle);
        _liveParticleCount--;
    }
    private Vector2 SampleEmissionShape(EmissionShapeData shape)
    {
        switch (shape.Type)
        {
            case EmissionShapeType.Point:
                return Vector2.Zero;
            case EmissionShapeType.CircleEdge:
            {
                var a = _random.NextFloat(0f, MathF.PI * 2f);
                return new Vector2(MathF.Cos(a), MathF.Sin(a)) * shape.Radius;
            }
            case EmissionShapeType.CircleFill:
            {
                var a = _random.NextFloat(0f, MathF.PI * 2f);
                var r = shape.Radius * MathF.Sqrt(_random.NextFloat(0f, 1f));
                return new Vector2(MathF.Cos(a), MathF.Sin(a)) * r;
            }
            case EmissionShapeType.Box:
            {
                return new Vector2(_random.NextFloat(-shape.BoxExtents.X, shape.BoxExtents.X),
                                    _random.NextFloat(-shape.BoxExtents.Y, shape.BoxExtents.Y));
            }
            default:
                return Vector2.Zero;
        }
    }

    #endregion
}
