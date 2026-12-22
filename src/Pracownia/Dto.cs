using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;

namespace StraznikPracowni
{
    /// <summary>
    /// Przesyłanie prostych klas danych (LocalAccount, InstalledProgram, StartupEntry…) między konsolą a agentem:
    /// publiczne pola ↔ słownik JSON. Daty jako „ticks” (czas lokalny), wyliczenia jako liczby.
    /// </summary>
    internal static class Dto
    {
        public static Dictionary<string, object> ToDict(object value)
        {
            var d = new Dictionary<string, object>();
            foreach (var f in value.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public))
                d[f.Name] = ToJsonValue(f.GetValue(value));
            return d;
        }

        public static List<Dictionary<string, object>> ToList<T>(IEnumerable<T> items) => items.Select(i => ToDict(i)).ToList();

        public static T FromDict<T>(object value) where T : new() => (T)FromDict(typeof(T), value);

        public static List<T> FromList<T>(object value) where T : new() =>
            value is IEnumerable e && !(value is string) ? e.Cast<object>().Select(FromDict<T>).ToList() : new List<T>();

        private static object FromDict(Type type, object value)
        {
            if (!(value is IDictionary<string, object> d)) return null;
            object result = Activator.CreateInstance(type);
            foreach (var f in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
                if (d.TryGetValue(f.Name, out var v)) f.SetValue(result, FromJsonValue(f.FieldType, v));
            return result;
        }

        private static object ToJsonValue(object v)
        {
            switch (v)
            {
                case null: return null;
                case string _: case bool _: case int _: case long _: return v;
                case DateTime t: return t.Ticks;
                case Enum e: return Convert.ToInt32(e, CultureInfo.InvariantCulture);
                case IEnumerable list: return list.Cast<object>().Select(ToJsonValue).ToList();
                default: return ToDict(v);
            }
        }

        private static object FromJsonValue(Type type, object v)
        {
            Type nullable = Nullable.GetUnderlyingType(type);
            if (v == null) return type.IsValueType && nullable == null ? Activator.CreateInstance(type) : null;
            Type t = nullable ?? type;
            if (t == typeof(string)) return Convert.ToString(v, CultureInfo.InvariantCulture);
            if (t == typeof(bool)) return v is bool b && b;
            if (t == typeof(int)) return Convert.ToInt32(v, CultureInfo.InvariantCulture);
            if (t == typeof(long)) return Convert.ToInt64(v, CultureInfo.InvariantCulture);
            if (t == typeof(DateTime)) return new DateTime(Convert.ToInt64(v, CultureInfo.InvariantCulture), DateTimeKind.Local);
            if (t.IsEnum) return Enum.ToObject(t, Convert.ToInt32(v, CultureInfo.InvariantCulture));
            if (t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>) && v is IEnumerable items)
            {
                Type item = t.GetGenericArguments()[0];
                var list = (IList)Activator.CreateInstance(t);
                foreach (var x in items) list.Add(FromJsonValue(item, x));
                return list;
            }
            return FromDict(t, v);
        }
    }
}
