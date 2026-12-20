using System.Text.Json.Serialization;
using Billing.Application.Modules.Invoicing.Exports;

namespace Billing.Application.Modules.Invoicing;

/// <summary>
/// The JSON metadata of what the module stores that no operation carries: the export job's saved cursor
/// (<c>IJobContext.SaveAsync</c>). The module's registration finds the context and contributes it.
/// </summary>
[JsonSerializable(typeof(ExportCursor))]
internal sealed partial class InvoicingJsonContext : JsonSerializerContext;
