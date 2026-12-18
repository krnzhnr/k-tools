// -*- coding: utf-8 -*-
using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace KTools_App.Core;

/// <summary>
/// Ограниченный канонический снимок значения настройки.
/// Формирует детерминированное текстовое представление значения и его глубокую копию,
/// чтобы сравнение значений не зависело от ссылочного равенства и не обходилось
/// без ограничений по глубине, количеству элементов и длине результата.
/// </summary>
public static class SettingsValueSnapshot
{
    /// <summary>
    /// Максимальная глубина обхода вложенных структур.
    /// </summary>
    public const int MaxDepth = 12;

    /// <summary>
    /// Максимальное количество посещённых узлов при построении снимка.
    /// </summary>
    public const int MaxNodes = 8192;

    /// <summary>
    /// Максимальная длина канонического представления в символах.
    /// </summary>
    public const int MaxCanonicalLength = 96 * 1024;

    private const int MaxCollectionItems = 8192;

    /// <summary>
    /// Состояние построения канонического представления: счётчик посещённых узлов
    /// и признак усечения по достигнутым границам.
    /// </summary>
    private sealed class DescribeState
    {
        internal int Nodes { get; set; }

        internal bool Truncated { get; set; }
    }

    /// <summary>
    /// Параметры сериализации для глубокого копирования и канонического снимка.
    /// </summary>
    public static JsonSerializerOptions CloneOptions { get; } = new()
    {
        IncludeFields = false,
        NumberHandling = JsonNumberHandling.AllowReadingFromString
    };

    /// <summary>
    /// Сравнить два значения настройки по ограниченному каноническому снимку.
    /// Если снимок хотя бы одного значения усечён границами, сравнение
    /// fail-closed: значения считаются различными, поэтому два разных больших
    /// значения никогда не могут быть признаны неизменными.
    /// </summary>
    /// <param name="left">Первое значение (кэш или существующее).</param>
    /// <param name="right">Второе значение (новое).</param>
    /// <returns>True, если значения эквивалентны и оба снимка построены полностью.</returns>
    public static bool AreEqual(object? left, object? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null)
        {
            return false;
        }

        if (IsScalar(left) && IsScalar(right))
        {
            return ScalarEquals(left!, right!);
        }

        if (!TryDescribe(left, out string? leftText, out bool leftTruncated) ||
            !TryDescribe(right, out string? rightText, out bool rightTruncated))
        {
            return false;
        }

        if (leftTruncated || rightTruncated)
        {
            return false;
        }

        return string.Equals(leftText, rightText, StringComparison.Ordinal);
    }

    /// <summary>
    /// Построить ограниченное каноническое представление значения настройки.
    /// </summary>
    /// <param name="value">Значение настройки.</param>
    /// <returns>Детерминированное текстовое представление значения.</returns>
    public static string Describe(object? value)
    {
        TryDescribe(value, out string? described, out _);
        return described ?? string.Empty;
    }

    /// <summary>
    /// Построить ограниченное каноническое представление значения и сообщить,
    /// был ли снимок усечён границами.
    /// </summary>
    /// <param name="value">Значение настройки.</param>
    /// <param name="described">Каноническое представление значения.</param>
    /// <param name="truncated">True, если представление не помещается в установленные границы.</param>
    /// <returns>True, если представление построено полностью и может использоваться для сравнения.</returns>
    public static bool TryDescribe(object? value, out string? described, out bool truncated)
    {
        var builder = new StringBuilder(256);
        var state = new DescribeState();
        DescribeCore(value, builder, 0, state);
        described = builder.ToString();
        truncated = state.Truncated || described.Length > MaxCanonicalLength;
        return !truncated;
    }

    /// <summary>
    /// Создать глубокую копию значения настройки.
    /// Неизменяемые значения возвращаются как есть, коллекции и словари копируются
    /// с сохранением конкретных типов, а остальные объекты копируются через JSON.
    /// Если копирование невозможно, возвращается исходный объект без изменений.
    /// </summary>
    /// <param name="value">Значение настройки.</param>
    /// <returns>Глубокая копия значения.</returns>
    public static object? Clone(object? value)
    {
        return CloneCore(value, 0);
    }

    private static bool IsScalar(object value)
    {
        return value is string
            or bool
            or char
            or sbyte
            or byte
            or short
            or ushort
            or int
            or uint
            or long
            or ulong
            or float
            or double
            or decimal
            or DateTime
            or DateTimeOffset
            or TimeSpan
            or Guid
            || value.GetType().IsEnum;
    }

    private static bool ScalarEquals(object left, object right)
    {
        if (left is string leftText && right is string rightText)
        {
            return string.Equals(leftText, rightText, StringComparison.Ordinal);
        }

        if (left is IFormattable leftFormattable && right is IFormattable rightFormattable)
        {
            if (left.GetType() != right.GetType())
            {
                return false;
            }

            try
            {
                return string.Equals(
                    leftFormattable.ToString(null, CultureInfo.InvariantCulture),
                    rightFormattable.ToString(null, CultureInfo.InvariantCulture),
                    StringComparison.Ordinal);
            }
            catch (Exception)
            {
                return left.Equals(right);
            }
        }

        return left.Equals(right);
    }

    private static object? CloneCore(object? value, int depth)
    {
        if (value is null || IsScalar(value))
        {
            return value;
        }

        if (value is JsonElement element)
        {
            return element.Clone();
        }

        if (depth >= MaxDepth)
        {
            return value;
        }

        Type type = value.GetType();
        if (value is IDictionary dictionary)
        {
            return CloneDictionary(dictionary, type, depth);
        }

        if (value is IEnumerable sequence)
        {
            return CloneSequence(sequence, type, depth);
        }

        return ClonePoco(value, type);
    }

    private static object CloneDictionary(IDictionary dictionary, Type type, int depth)
    {
        IDictionary? target = null;
        if (!type.IsAbstract && !type.IsInterface && !type.IsArray)
        {
            try
            {
                target = Activator.CreateInstance(type) as IDictionary;
            }
            catch (Exception)
            {
                target = null;
            }
        }

        target ??= new Dictionary<object, object?>();

        int count = 0;
        try
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                if (count >= MaxCollectionItems)
                {
                    break;
                }

                target.Add(CloneCore(entry.Key, depth + 1)!, CloneCore(entry.Value, depth + 1));
                count++;
            }
        }
        catch (Exception)
        {
            return dictionary;
        }

        return target;
    }

    private static object CloneSequence(object value, Type type, int depth)
    {
        if (value is not IEnumerable sequence)
        {
            return value;
        }

        if (type.IsArray)
        {
            if (value is not Array source)
            {
                return value;
            }

            Type elementType = type.GetElementType() ?? typeof(object);
            Array target = Array.CreateInstance(elementType, source.Length);
            for (int index = 0; index < source.Length; index++)
            {
                try
                {
                    target.SetValue(CloneCore(source.GetValue(index), depth + 1), index);
                }
                catch (Exception)
                {
                    return value;
                }
            }

            return target;
        }

        if (type.IsGenericType &&
            type.GetGenericTypeDefinition() == typeof(List<>) &&
            !type.IsAbstract &&
            !type.IsInterface)
        {
            try
            {
                var list = (IList)Activator.CreateInstance(type)!;
                int count = 0;
                foreach (object? item in sequence)
                {
                    if (count >= MaxCollectionItems)
                    {
                        break;
                    }

                    list.Add(CloneCore(item, depth + 1));
                    count++;
                }

                return list;
            }
            catch (Exception)
            {
                return value;
            }
        }

        // Обобщённые коллекции (HashSet<T>, Queue<T> и прочие): копия того же типа
        // через метод Add, чтобы мутация выданной копии не меняла кэш в обход AreEqual.
        if (!type.IsAbstract && !type.IsInterface)
        {
            try
            {
                object? target = Activator.CreateInstance(type);
                if (target is IList targetList)
                {
                    int count = 0;
                    foreach (object? item in sequence)
                    {
                        if (count >= MaxCollectionItems)
                        {
                            break;
                        }

                        targetList.Add(CloneCore(item, depth + 1));
                        count++;
                    }

                    return targetList;
                }

                MethodInfo? addMethod = type.GetMethod("Add");
                if (target != null && addMethod != null && addMethod.GetParameters().Length == 1)
                {
                    int count = 0;
                    foreach (object? item in sequence)
                    {
                        if (count >= MaxCollectionItems)
                        {
                            break;
                        }

                        addMethod.Invoke(target, new[] { CloneCore(item, depth + 1) });
                        count++;
                    }

                    return target;
                }
            }
            catch (Exception)
            {
                // Ниже — JSON-fallback для типов без конструктора без параметров.
            }
        }

        // JSON-fallback для всех прочих IEnumerable: глубокая копия через сериализацию.
        return ClonePoco(value, type);
    }

    private static object ClonePoco(object value, Type type)
    {
        try
        {
            JsonElement element = JsonSerializer.SerializeToElement(value, type, CloneOptions);
            return element.Deserialize(type, CloneOptions) ?? value;
        }
        catch (Exception)
        {
            return value;
        }
    }

    private static void DescribeCore(object? value, StringBuilder builder, int depth, DescribeState state)
    {
        if (state.Nodes++ >= MaxNodes || builder.Length >= MaxCanonicalLength)
        {
            state.Truncated = true;
            builder.Append('~');
            return;
        }

        if (value is null)
        {
            builder.Append("n;");
            return;
        }

        if (value is JsonElement jsonElement)
        {
            DescribeJsonElement(jsonElement, builder, depth, state);
            return;
        }

        if (IsScalar(value))
        {
            DescribeScalar(value, builder);
            return;
        }

        if (depth >= MaxDepth)
        {
            builder.Append("d;");
            return;
        }

        Type type = value.GetType();
        if (value is IDictionary dictionary)
        {
            DescribeDictionary(dictionary, builder, depth, state);
            return;
        }

        if (value is IEnumerable sequence)
        {
            DescribeSequence(sequence, builder, depth, state);
            return;
        }

        try
        {
            JsonElement element = JsonSerializer.SerializeToElement(value, type, CloneOptions);
            DescribeJsonElement(element, builder, depth, state);
        }
        catch (Exception)
        {
            state.Truncated = true;
            builder.Append("o:").Append(type.Name).Append(';');
        }
    }

    private static void DescribeScalar(object value, StringBuilder builder)
    {
        switch (value)
        {
            case string text:
                builder.Append("s:").Append(text.Length.ToString(CultureInfo.InvariantCulture))
                    .Append(':').Append(text).Append(';');
                return;
            case bool flag:
                builder.Append(flag ? "b:1;" : "b:0;");
                return;
        }

        Type type = value.GetType();
        if (type.IsEnum)
        {
            builder.Append("e:").Append(type.FullName).Append(':')
                .Append(Convert.ToInt64(value, CultureInfo.InvariantCulture)).Append(';');
            return;
        }

        if (value is IFormattable formattable)
        {
            builder.Append("v:").Append(type.FullName).Append(':');
            try
            {
                builder.Append(formattable.ToString(null, CultureInfo.InvariantCulture));
            }
            catch (Exception)
            {
                builder.Append("unavailable");
            }

            builder.Append(';');
            return;
        }

        builder.Append("v:").Append(type.FullName).Append(':').Append(value).Append(';');
    }

    private static void DescribeDictionary(IDictionary dictionary, StringBuilder builder, int depth, DescribeState state)
    {
        var entries = new List<KeyValuePair<string, string>>(Math.Min(dictionary.Count, MaxCollectionItems));
        int count = 0;
        foreach (DictionaryEntry entry in dictionary)
        {
            if (count >= MaxCollectionItems)
            {
                state.Truncated = true;
                break;
            }

            var entryBuilder = new StringBuilder(64);
            DescribeCore(entry.Value, entryBuilder, depth + 1, state);
            entries.Add(new KeyValuePair<string, string>(
                entry.Key?.ToString() ?? string.Empty,
                entryBuilder.ToString()));
            count++;
        }

        entries.Sort(static (left, right) => string.CompareOrdinal(left.Key, right.Key));

        builder.Append("d{");
        foreach (KeyValuePair<string, string> entry in entries)
        {
            builder.Append(entry.Key).Append('=').Append(entry.Value).Append(';');
            if (builder.Length >= MaxCanonicalLength)
            {
                state.Truncated = true;
                break;
            }
        }

        builder.Append('}');
    }

    private static void DescribeSequence(IEnumerable sequence, StringBuilder builder, int depth, DescribeState state)
    {
        builder.Append("l[");
        int count = 0;
        foreach (object? item in sequence)
        {
            if (count >= MaxCollectionItems)
            {
                state.Truncated = true;
                builder.Append('~');
                break;
            }

            DescribeCore(item, builder, depth + 1, state);
            count++;
            if (builder.Length >= MaxCanonicalLength)
            {
                state.Truncated = true;
                builder.Append('~');
                break;
            }
        }

        builder.Append(']');
    }

    private static void DescribeJsonElement(JsonElement element, StringBuilder builder, int depth, DescribeState state)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                builder.Append("d{");
                var properties = new List<JsonProperty>();
                foreach (JsonProperty property in element.EnumerateObject())
                {
                    properties.Add(property);
                }

                properties.Sort(static (left, right) => string.CompareOrdinal(left.Name, right.Name));
                foreach (JsonProperty property in properties)
                {
                    builder.Append(property.Name).Append('=');
                    DescribeJsonElement(property.Value, builder, depth + 1, state);
                    builder.Append(';');
                    if (builder.Length >= MaxCanonicalLength)
                    {
                        state.Truncated = true;
                        break;
                    }
                }

                builder.Append('}');
                return;

            case JsonValueKind.Array:
                builder.Append("l[");
                foreach (JsonElement item in element.EnumerateArray())
                {
                    DescribeJsonElement(item, builder, depth + 1, state);
                    if (builder.Length >= MaxCanonicalLength)
                    {
                        state.Truncated = true;
                        builder.Append('~');
                        break;
                    }
                }

                builder.Append(']');
                return;

            case JsonValueKind.String:
                DescribeScalar(element.GetString() ?? string.Empty, builder);
                return;

            case JsonValueKind.True:
                builder.Append("b:1;");
                return;

            case JsonValueKind.False:
                builder.Append("b:0;");
                return;

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                builder.Append("n;");
                return;

            default:
                builder.Append("n:").Append(element.GetRawText()).Append(';');
                return;
        }
    }
}
