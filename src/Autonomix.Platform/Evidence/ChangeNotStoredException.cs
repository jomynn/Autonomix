namespace Autonomix.Platform.Evidence;

/// <summary>
/// A change that removes a permission (revoke a token, disable or delete an MCP server, drift) could not be stored because its record could
/// not be written. The permission is already blocked in this process; the message tells the Owner exactly what is and is not stored. The API
/// answers 500 with this message, never a success.
/// </summary>
public sealed class ChangeNotStoredException(string message, Exception inner) : Exception(message, inner);
