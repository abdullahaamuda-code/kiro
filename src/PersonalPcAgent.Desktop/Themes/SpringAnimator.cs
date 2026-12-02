namespace PersonalPcAgent.Desktop.Themes;

/// <summary>
/// Frame-rate independent damped harmonic spring for organic UI and audio-reactive character motion.
/// </summary>
public sealed class SpringAnimator
{
    public double Value { get; private set; }
    public double Velocity { get; private set; }
    public double Target { get; set; }

    public double Stiffness { get; set; }
    public double Damping { get; set; }

    public SpringAnimator(double initialValue = 0.0, double stiffness = 220.0, double damping = 18.0)
    {
        Value = initialValue;
        Target = initialValue;
        Stiffness = stiffness;
        Damping = damping;
    }

    public void Reset(double value = 0.0)
    {
        Value = value;
        Target = value;
        Velocity = 0.0;
    }

    public double Update(double dt)
    {
        if (dt <= 0)
        {
            return Value;
        }

        // Clamp dt to prevent instability across frame hitches
        if (dt > 0.05)
        {
            dt = 0.05;
        }

        var force = -Stiffness * (Value - Target);
        var dampingForce = -Damping * Velocity;
        var accel = force + dampingForce;

        Velocity += accel * dt;
        Value += Velocity * dt;
        return Value;
    }
}
