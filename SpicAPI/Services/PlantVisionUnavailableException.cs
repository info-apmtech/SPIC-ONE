namespace SpicAPI.Services;

public sealed class PlantVisionUnavailableException : Exception
{
    public PlantVisionUnavailableException(string message) : base(message) { }
}
