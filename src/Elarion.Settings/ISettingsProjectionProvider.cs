namespace Elarion.Settings;

/// <summary>
/// Marks an <c>IConfigurationProvider</c> as a <i>projection</i> of the settings resolver (the one
/// <c>AddElarionSettingsConfiguration</c> adds). The resolver skips projection providers when it reads the configuration
/// layer, so the projection never feeds back into the value it is derived from.
/// </summary>
public interface ISettingsProjectionProvider;
