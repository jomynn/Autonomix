using System.Collections;
using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Autonomix.Platform.Persistence;

/// <summary>
/// The SQLite driver hands a BLOB to <c>GetString</c> as text, so a BLOB holding the bytes of "VerifiedMerge" would read as that text and
/// no value converter could tell them apart. This puts a reader in front of every query that reports a cell of storage class BLOB, read as
/// text, as <see cref="Value"/>. No enum member, completion method or hash input is that value, so a strict enum reads its fallback, a
/// completion reads Unresolved and an evidence record fails its hash. Which cells count is decided by the stored type, never by the name
/// of the column, so a renamed column in a query cannot get past it. Nothing is written back. No mapped property holds bytes.
/// </summary>
public sealed class BlobGuardInterceptor : DbCommandInterceptor
{
    /// <summary>What a BLOB reads as when it is read as text. It starts with a control character and no stored name does.</summary>
    public const string Value = "\u0001blob";

    public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result) => new BlobGuardReader(result);

    public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
        CancellationToken cancellationToken = default) => new(new BlobGuardReader(result));
}

internal sealed class BlobGuardReader(DbDataReader inner) : DbDataReader
{
    private bool IsBlob(int i) => !inner.IsDBNull(i) && inner.GetFieldType(i) == typeof(byte[]);

    public override string GetString(int ordinal) => IsBlob(ordinal) ? BlobGuardInterceptor.Value : inner.GetString(ordinal);

    public override T GetFieldValue<T>(int ordinal) =>
        typeof(T) == typeof(string) && IsBlob(ordinal) ? (T)(object)BlobGuardInterceptor.Value : inner.GetFieldValue<T>(ordinal);

    public override Task<T> GetFieldValueAsync<T>(int ordinal, CancellationToken cancellationToken) =>
        typeof(T) == typeof(string) && IsBlob(ordinal) ? Task.FromResult((T)(object)BlobGuardInterceptor.Value) : inner.GetFieldValueAsync<T>(ordinal, cancellationToken);

    // Everything else is passed through.
    public override object this[int ordinal] => inner[ordinal];
    public override object this[string name] => inner[name];
    public override int Depth => inner.Depth;
    public override int FieldCount => inner.FieldCount;
    public override bool HasRows => inner.HasRows;
    public override bool IsClosed => inner.IsClosed;
    public override int RecordsAffected => inner.RecordsAffected;
    public override bool GetBoolean(int ordinal) => inner.GetBoolean(ordinal);
    public override byte GetByte(int ordinal) => inner.GetByte(ordinal);
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length) => inner.GetBytes(ordinal, dataOffset, buffer, bufferOffset, length);
    public override char GetChar(int ordinal) => inner.GetChar(ordinal);
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length) => inner.GetChars(ordinal, dataOffset, buffer, bufferOffset, length);
    public override string GetDataTypeName(int ordinal) => inner.GetDataTypeName(ordinal);
    public override DateTime GetDateTime(int ordinal) => inner.GetDateTime(ordinal);
    public override decimal GetDecimal(int ordinal) => inner.GetDecimal(ordinal);
    public override double GetDouble(int ordinal) => inner.GetDouble(ordinal);
    public override IEnumerator GetEnumerator() => ((IEnumerable)inner).GetEnumerator();
    public override Type GetFieldType(int ordinal) => inner.GetFieldType(ordinal);
    public override float GetFloat(int ordinal) => inner.GetFloat(ordinal);
    public override Guid GetGuid(int ordinal) => inner.GetGuid(ordinal);
    public override short GetInt16(int ordinal) => inner.GetInt16(ordinal);
    public override int GetInt32(int ordinal) => inner.GetInt32(ordinal);
    public override long GetInt64(int ordinal) => inner.GetInt64(ordinal);
    public override string GetName(int ordinal) => inner.GetName(ordinal);
    public override int GetOrdinal(string name) => inner.GetOrdinal(name);
    public override object GetValue(int ordinal) => inner.GetValue(ordinal);
    public override int GetValues(object[] values) => inner.GetValues(values);
    public override bool IsDBNull(int ordinal) => inner.IsDBNull(ordinal);
    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => inner.IsDBNullAsync(ordinal, cancellationToken);
    public override bool NextResult() => inner.NextResult();
    public override Task<bool> NextResultAsync(CancellationToken cancellationToken) => inner.NextResultAsync(cancellationToken);
    public override bool Read() => inner.Read();
    public override Task<bool> ReadAsync(CancellationToken cancellationToken) => inner.ReadAsync(cancellationToken);
    public override DataTable? GetSchemaTable() => inner.GetSchemaTable();
    public override void Close() => inner.Close();
    public override Task CloseAsync() => inner.CloseAsync();
    public override ValueTask DisposeAsync() => inner.DisposeAsync();
    protected override void Dispose(bool disposing) { if (disposing) inner.Dispose(); }
}
