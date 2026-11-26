namespace CoralMicroNet
{
    /// <summary>One detected object. Coordinates are normalised to 0..1 of the input image.</summary>
    public sealed class Detection
    {
        public int ClassId;
        public float Score;
        public float Top, Left, Bottom, Right;

        public override string ToString() => $"class {ClassId} {Score:P0} [{Left:F3},{Top:F3} - {Right:F3},{Bottom:F3}]";
    }
}
