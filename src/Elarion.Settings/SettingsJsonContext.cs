using System.Text.Json.Serialization;

namespace Elarion.Settings;

/// <summary>
/// The JSON metadata of what the settings add to an error (<see cref="SettingWriteFailure"/>): it travels as the data of an
/// <c>AppError</c>, which is an <see cref="object"/>, so no context of an application or a module reaches it.
/// </summary>
[JsonSerializable(typeof(SettingWriteFailure))]
internal sealed partial class SettingsJsonContext : JsonSerializerContext;
