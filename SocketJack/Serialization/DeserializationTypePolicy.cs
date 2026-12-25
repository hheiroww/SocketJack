using SocketJack.Net;
using SocketJack.Net.P2P;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json.Serialization;

namespace SocketJack.Serialization {
    internal static class DeserializationTypePolicy {
        internal static void Validate(Type type, ISocket socket) => Visit(type, socket, new HashSet<Type>());

        internal static bool IgnoredOnRead(MemberInfo member) =>
            member.GetCustomAttribute<JsonIgnoreAttribute>(false)?.Condition is JsonIgnoreCondition.Always or JsonIgnoreCondition.WhenReading;

        private static void Visit(Type type, ISocket socket, HashSet<Type> seen) {
            if (type == null || type.IsPointer || type.IsByRef || type.ContainsGenericParameters ||
                typeof(Type).IsAssignableFrom(type) || typeof(Delegate).IsAssignableFrom(type) ||
                socket.Options.Blacklist.Contains(type) || !socket.Options.Whitelist.Contains(type))
                throw new TypeNotAllowedException(type?.FullName ?? "null");
            InboundMessageSecurity.ValidateGraphType(socket, type, seen.Count == 0);
            if (typeof(ISocket).IsAssignableFrom(type) || typeof(NetworkConnection).IsAssignableFrom(type) ||
                typeof(System.Net.Sockets.Socket).IsAssignableFrom(type) || typeof(ISerializer).IsAssignableFrom(type) ||
                typeof(MemberInfo).IsAssignableFrom(type) || typeof(Assembly).IsAssignableFrom(type) ||
                typeof(Module).IsAssignableFrom(type) || typeof(AssemblyName).IsAssignableFrom(type) ||
                typeof(System.IO.Stream).IsAssignableFrom(type) || typeof(System.Diagnostics.Process).IsAssignableFrom(type) ||
                typeof(System.IO.FileSystemInfo).IsAssignableFrom(type) || typeof(System.Diagnostics.ProcessStartInfo).IsAssignableFrom(type) ||
                typeof(System.Security.Principal.IPrincipal).IsAssignableFrom(type) || typeof(System.Security.Principal.IIdentity).IsAssignableFrom(type) ||
                typeof(NetworkOptions).IsAssignableFrom(type) || type == typeof(NetworkAuthorizationOptions) || type == typeof(VerifiedAssemblyRegistry))
                throw new TypeNotAllowedException(type.FullName);
            if (!seen.Add(type)) return;
            if (seen.Count > 128) throw new TypeNotAllowedException("Object graph is too complex.");
            if (socket.Options.SafeMode) socket.Options.VerifiedAssemblies.Verify(type.Assembly);
            if (type.IsArray) { Visit(type.GetElementType(), socket, seen); return; }
            if (type.IsGenericType) foreach (Type argument in type.GetGenericArguments()) Visit(argument, socket, seen);
            if (type.IsPrimitive || type.IsEnum || type == typeof(string) || type == typeof(decimal) ||
                type == typeof(DateTime) || type == typeof(Guid) || type == typeof(TimeSpan)) return;
            // Wrappers/redirects carry inert metadata and have an explicit checked payload decoding path.
            if (type == typeof(Wrapper) || type == typeof(PeerRedirect)) return;
            foreach (var attribute in type.GetCustomAttributes<JsonDerivedTypeAttribute>())
                Visit(attribute.DerivedType, socket, seen);
            if (typeof(IEnumerable).IsAssignableFrom(type)) {
                VisitCollection(type, socket, seen);
                return;
            }

            // A nested value may be read directly by System.Text.Json. Include declared private
            // members on each base type as well as optional public fields in the active contract.
            bool includeFields = (socket.Options.Serializer as Json.JsonSerializer)?.JsonOptions.IncludeFields == true;
            const BindingFlags flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly;
            for (var owner = type; owner != null && owner != typeof(object); owner = owner.BaseType) {
                foreach (var field in owner.GetFields(flags)) {
                    if ((includeFields && field.IsPublic || field.IsDefined(typeof(JsonIncludeAttribute), false)) && !IgnoredOnRead(field))
                        Visit(field.FieldType, socket, seen);
                }
                foreach (var property in owner.GetProperties(flags)) {
                    if (property.GetIndexParameters().Length != 0 || IgnoredOnRead(property)) continue;
                    if (property.GetMethod?.IsPublic == true || property.SetMethod?.IsPublic == true || property.IsDefined(typeof(JsonIncludeAttribute), false))
                        Visit(property.PropertyType, socket, seen);
                }
            }
        }

        private static void VisitCollection(Type type, ISocket socket, HashSet<Type> seen) {
            // A non-generic subclass can inherit a typed list or dictionary. Validate all
            // element contracts even when the concrete class itself has no type arguments.
            bool typed = type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IEnumerable<>);
            foreach (Type contract in type.GetInterfaces()) {
                if (!contract.IsGenericType || contract.GetGenericTypeDefinition() != typeof(IEnumerable<>)) continue;
                typed = true;
                Type element = contract.GetGenericArguments()[0];
                if (element.IsGenericType && element.GetGenericTypeDefinition() == typeof(KeyValuePair<,>)) {
                    Type[] pair = element.GetGenericArguments();
                    if (typeof(IDictionary<,>).MakeGenericType(pair).IsAssignableFrom(type) ||
                        typeof(IReadOnlyDictionary<,>).MakeGenericType(pair).IsAssignableFrom(type)) {
                        // The pair is an enumerator detail. The key and value are wire types.
                        Visit(pair[0], socket, seen);
                        Visit(pair[1], socket, seen);
                        continue;
                    }
                }
                Visit(element, socket, seen);
            }
            if (!typed) throw new TypeNotAllowedException(type.FullName);
        }
    }
}
