/*
Copyright 2024 The Spice.ai OSS Authors

Permission is hereby granted, free of charge, to any person obtaining a copy
of this software and associated documentation files (the "Software"), to deal
in the Software without restriction, including without limitation the rights
to use, copy, modify, merge, publish, distribute, sublicense, and/or sell
copies of the Software, and to permit persons to whom the Software is
furnished to do so, subject to the following conditions:

The above copyright notice and this permission notice shall be included in all
copies or substantial portions of the Software.

THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR
IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF MERCHANTABILITY,
FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL THE
AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER
LIABILITY, WHETHER IN AN ACTION OF CONTRACT, TORT OR OTHERWISE, ARISING FROM,
OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE
SOFTWARE.
*/

using Google.Protobuf;
using Google.Protobuf.WellKnownTypes;

namespace Spice.Flight;

/// <summary>
/// The Flight SQL messages a prepared statement needs, encoded by hand so the SDK does not
/// depend on a Flight SQL package. Field numbers come from Arrow's <c>format/FlightSql.proto</c>.
/// </summary>
internal static class FlightSqlMessages
{
    internal const string CreatePreparedStatementAction = "CreatePreparedStatement";
    internal const string ClosePreparedStatementAction = "ClosePreparedStatement";

    private const string TypeUrlPrefix = "type.googleapis.com/arrow.flight.protocol.sql.";

    /// <summary><c>ActionCreatePreparedStatementRequest { string query = 1; }</c></summary>
    internal static byte[] CreatePreparedStatementRequest(string query) =>
        Pack("ActionCreatePreparedStatementRequest", output =>
        {
            output.WriteTag(1, WireFormat.WireType.LengthDelimited);
            output.WriteString(query);
        });

    /// <summary><c>ActionClosePreparedStatementRequest { bytes prepared_statement_handle = 1; }</c></summary>
    internal static byte[] ClosePreparedStatementRequest(ByteString handle) =>
        Pack("ActionClosePreparedStatementRequest", output => WriteHandle(output, handle));

    /// <summary><c>CommandPreparedStatementQuery { bytes prepared_statement_handle = 1; }</c></summary>
    internal static byte[] PreparedStatementQuery(ByteString handle) =>
        Pack("CommandPreparedStatementQuery", output => WriteHandle(output, handle));

    /// <summary>
    /// Reads <c>prepared_statement_handle</c> from the <c>ActionCreatePreparedStatementResult</c>
    /// a server returns, packed in an <c>Any</c>, as the body of the action's result.
    /// </summary>
    internal static ByteString ReadCreatePreparedStatementResult(ByteString body)
    {
        var any = Any.Parser.ParseFrom(body);
        if (!any.TypeUrl.EndsWith(".ActionCreatePreparedStatementResult", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Expected an ActionCreatePreparedStatementResult, but the server returned '{any.TypeUrl}'.");
        }

        return ReadBytesField(any.Value, 1) ?? ByteString.Empty;
    }

    /// <summary>
    /// Reads the handle from a <c>DoPutPreparedStatementResult</c>, which a server may return as
    /// the application metadata of a DoPut that binds parameters. Returns null when the server
    /// sent none, in which case the handle from the create result stays in use.
    /// </summary>
    internal static ByteString? ReadDoPutPreparedStatementResult(ByteString? applicationMetadata)
    {
        if (applicationMetadata == null || applicationMetadata.IsEmpty)
        {
            return null;
        }

        return ReadBytesField(applicationMetadata, 1);
    }

    private static void WriteHandle(CodedOutputStream output, ByteString handle)
    {
        output.WriteTag(1, WireFormat.WireType.LengthDelimited);
        output.WriteBytes(handle);
    }

    private static ByteString? ReadBytesField(ByteString message, int fieldNumber)
    {
        var input = message.CreateCodedInput();
        ByteString? value = null;
        uint tag;
        while ((tag = input.ReadTag()) != 0)
        {
            if (WireFormat.GetTagFieldNumber(tag) == fieldNumber &&
                WireFormat.GetTagWireType(tag) == WireFormat.WireType.LengthDelimited)
            {
                value = input.ReadBytes();
            }
            else
            {
                input.SkipLastField();
            }
        }

        return value;
    }

    private static byte[] Pack(string messageName, Action<CodedOutputStream> write)
    {
        using var buffer = new MemoryStream();
        using (var output = new CodedOutputStream(buffer, leaveOpen: true))
        {
            write(output);
            output.Flush();
        }

        return new Any { TypeUrl = TypeUrlPrefix + messageName, Value = ByteString.CopyFrom(buffer.ToArray()) }
            .ToByteArray();
    }
}
