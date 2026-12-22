/// One collision layer table for the whole project (physics CollisionFilter bits).
/// Cars and capsules do not collide physically: the server detects car hits on characters (CarHitSystem) and turns
/// them into ragdoll triggers; the Character Controller still decollides from cars, so you cannot walk through one.
public static class Layers
{
    public const uint Static = 1u << 0, Capsule = 1u << 1, Ragdoll = 1u << 2, Car = 1u << 3, Dummy = 1u << 4, Part = 1u << 5, Proxy = 1u << 6;
    public const uint CarCollides = Static | Car | Dummy | Part;
    public const uint CapsuleCollides = ~(Ragdoll | Part);
}
