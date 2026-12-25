using System;
using System.Text.Json.Serialization;
using System.Text.Json;

namespace SocketJack.Serialization.Json.Converters {
    public partial class TypeConverter : JsonConverter<Type> {

        public override Type Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) {
            // Only the local socket allowlist resolves message contracts. JSON data must
            // never request CLR type loading, including when this converter is used directly.
            throw new JsonException("Runtime types cannot be read from a message.");
        }

        public override void Write(Utf8JsonWriter writer, Type value, JsonSerializerOptions options) {
            string typeName = value.Namespace + "." + value.Name;
            writer.WriteStringValue(typeName);
        }

    }
}
