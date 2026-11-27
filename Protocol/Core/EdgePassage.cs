namespace Curitor.Core.Abstractions
{
    /// <summary>
    /// Which moves between two points a walker may make when cells are separated by edges that can be closed (a cliff between two height levels,
    /// open at a ramp or stairs). Positions are milli-units (1000 = one tile width). Movers (character, horde) ask it for every step; they never
    /// learn how the edges are stored, so a product adapts its world data to this port. The query must be pure and allocation free: the same input
    /// gives the same answer, and it is called many times per step.
    /// </summary>
    public interface IEdgePassage
    {
        /// <summary>
        /// True when a straight step from the first point to the second crosses no closed edge. A step inside one cell is always open. Whether the
        /// target point itself is walkable is not asked here (that is the obstacle or walk rule of the mover).
        /// </summary>
        bool CanMove(int fromXMilli, int fromYMilli, int toXMilli, int toYMilli);
    }

    /// <summary>The passage without any closed edge: every move is open. Movers treat null as this one.</summary>
    public sealed class OpenEdgePassage : IEdgePassage
    {
        public static readonly OpenEdgePassage Instance = new OpenEdgePassage();

        private OpenEdgePassage() { }

        public bool CanMove(int fromXMilli, int fromYMilli, int toXMilli, int toYMilli) => true;
    }
}
