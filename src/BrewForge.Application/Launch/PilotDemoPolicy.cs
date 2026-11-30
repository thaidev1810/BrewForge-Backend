namespace BrewForge.Application.Launch;

/// <summary>Resolved by the host from explicit configuration AND environment/database guards.</summary>
public sealed record PilotDemoPolicy(bool Enabled);
public sealed record PilotCapabilitiesDto(bool DemoTenMinutes, int DurationMinutes);
