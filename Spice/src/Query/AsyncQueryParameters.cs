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

using System.Text.Json;
using Spice.Params;

namespace Spice.Query;

internal static class AsyncQueryParameters
{
    /// <summary>
    /// Returns the JSON value the runtime binds for each parameter of an async query: the value a
    /// <see cref="Param"/> holds, or the value itself.
    /// </summary>
    /// <exception cref="ArgumentException">
    /// Thrown when a parameter cannot be written as JSON, or is written as a JSON array or object:
    /// the runtime binds only a string, a number, a boolean or null.
    /// </exception>
    internal static JsonElement[] Encode(object?[] values, string paramName)
    {
        var encoded = new JsonElement[values.Length];
        for (var i = 0; i < values.Length; i++)
        {
            var value = values[i] is Param param ? param.Value : values[i];
            var typeName = value?.GetType().Name ?? "null";

            JsonElement element;
            try
            {
                using var document = JsonDocument.Parse(JsonSerializer.SerializeToUtf8Bytes(value));
                element = document.RootElement.Clone();
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or JsonException)
            {
                throw new ArgumentException(
                    $"Parameter ${i + 1} ({typeName}) cannot be sent with an async query: {e.Message}", paramName, e);
            }

            if (element.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                var kind = element.ValueKind == JsonValueKind.Array ? "array" : "object";
                throw new ArgumentException(
                    $"Parameter ${i + 1} ({typeName}) is written as a JSON {kind}, and an async query binds only a string, a number, a boolean or null.",
                    paramName);
            }

            encoded[i] = element;
        }

        return encoded;
    }
}
