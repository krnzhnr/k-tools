// -*- coding: utf-8 -*-
using System.Globalization;
using System.Text;
using System.Text.Json;

using KTools_App.Core;

namespace KTools_App.SelfTest;

internal static partial class SelfTestRunner
{
    /// <summary>
    /// Приводит значение настройки к канонической строке для сравнения снапшота:
    /// строковые и числовые представления одного значения совпадают, составные
    /// (списки, словари) сравниваются по содержимому с сортировкой ключей,
    /// а не по порядку из файла или типу среды.
    /// </summary>
    private static string CanonicalSettingsValue(object? value)
    {
        if (value is null)
        {
            return "пусто";
        }

        if (value is JsonElement element)
        {
            // Верхний уровень строк без кавычек: совпадает с типизированным чтением.
            if (element.ValueKind == JsonValueKind.String)
            {
                return element.GetString() ?? string.Empty;
            }

            return CanonicalJsonElement(element);
        }

        if (value is bool flag)
        {
            return flag ? "True" : "False";
        }

        if (value is System.Collections.IDictionary dictionary)
        {
            var keys = new List<string>();
            foreach (object? key in dictionary.Keys)
            {
                keys.Add(key?.ToString() ?? string.Empty);
            }

            keys.Sort(StringComparer.Ordinal);
            var parts = new List<string>(keys.Count);
            foreach (string key in keys)
            {
                parts.Add(CanonicalJsonString(key) + ":" + CanonicalNestedValue(dictionary[key]));
            }

            return "{" + string.Join(",", parts) + "}";
        }

        if (value is System.Collections.IEnumerable sequence && value is not string)
        {
            var items = new List<string>();
            foreach (object? item in sequence)
            {
                items.Add(CanonicalNestedValue(item));
            }

            return "[" + string.Join(",", items) + "]";
        }

        if (value is IFormattable formattable)
        {
            return formattable.ToString(null, CultureInfo.InvariantCulture);
        }

        return value.ToString() ?? "пусто";
    }

    /// <summary>
    /// Приводит элемент JSON к канонической строке: ключи объектов сортируются,
    /// логическое и числовое совпадают с типизированным чтением.
    /// </summary>
    private static string CanonicalJsonElement(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                var parts = new List<string>();
                foreach (JsonProperty property in element.EnumerateObject()
                    .OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    parts.Add(CanonicalJsonString(property.Name) + ":" + CanonicalJsonElement(property.Value));
                }

                return "{" + string.Join(",", parts) + "}";
            case JsonValueKind.Array:
                var items = new List<string>();
                foreach (JsonElement item in element.EnumerateArray())
                {
                    items.Add(CanonicalJsonElement(item));
                }

                return "[" + string.Join(",", items) + "]";
            case JsonValueKind.String:
                return CanonicalJsonString(element.GetString() ?? string.Empty);
            case JsonValueKind.True:
                return "True";
            case JsonValueKind.False:
                return "False";
            case JsonValueKind.Number:
                if (element.TryGetDouble(out double number))
                {
                    return number.ToString(CultureInfo.InvariantCulture);
                }

                break;
            default:
                break;
        }

        if (element.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
        {
            return "пусто";
        }

        try
        {
            return element.GetRawText();
        }
        catch (InvalidOperationException)
        {
            return element.ToString();
        }
    }

    /// <summary>
    /// Приводит вложенное составное значение среды к канонической строке:
    /// строки экранируются как в JSON, остальное совпадает с верхним уровнем.
    /// </summary>
    private static string CanonicalNestedValue(object? value)
    {
        if (value is string text)
        {
            return CanonicalJsonString(text);
        }

        return CanonicalSettingsValue(value);
    }

    /// <summary>
    /// Экранирует строку для канонического JSON: кавычки, наклонные и управляющие.
    /// </summary>
    private static string CanonicalJsonString(string text)
    {
        var builder = new StringBuilder(text.Length + 2);
        builder.Append('"');
        foreach (char c in text)
        {
            switch (c)
            {
                case '"':
                    builder.Append("\\\"");
                    break;
                case '\\':
                    builder.Append("\\\\");
                    break;
                case (char)13:
                    // Возврат каретки кодами символов: наклонная (92) плюс r (114).
                    builder.Append((char)92);
                    builder.Append((char)114);
                    break;
                case '\n':
                    builder.Append("\\n");
                    break;
                case '\t':
                    builder.Append("\\t");
                    break;
                default:
                    if (c < ' ')
                    {
                        builder.Append("\\u");
                        builder.Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    }
                    else
                    {
                        builder.Append(c);
                    }

                    break;
            }
        }

        builder.Append('"');
        return builder.ToString();
    }

    /// <summary>
    /// Значение флага по умолчанию из схемы.
    /// </summary>
    private static bool DefaultBoolValue(SettingField field) => field.DefaultValue is bool flag && flag;

    /// <summary>
    /// Строковое значение по умолчанию из схемы.
    /// </summary>
    private static string DefaultStringValue(SettingField field) => field.DefaultValue?.ToString() ?? string.Empty;

    /// <summary>
    /// Целое значение по умолчанию из схемы.
    /// </summary>
    private static int DefaultIntValue(SettingField field)
    {
        if (field.DefaultValue is int integer)
        {
            return integer;
        }

        if (field.DefaultValue is double number)
        {
            return (int)number;
        }

        if (field.DefaultValue is float singleValue)
        {
            return (int)singleValue;
        }

        return int.TryParse(
            field.DefaultValue?.ToString(),
            NumberStyles.Integer,
            CultureInfo.InvariantCulture,
            out int parsed)
            ? parsed
            : 0;
    }

    /// <summary>
    /// Дробное значение по умолчанию из схемы.
    /// </summary>
    private static double DefaultDoubleValue(SettingField field)
    {
        if (field.DefaultValue is double number)
        {
            return number;
        }

        if (field.DefaultValue is float singleValue)
        {
            return singleValue;
        }

        if (field.DefaultValue is int integer)
        {
            return integer;
        }

        return double.TryParse(
            field.DefaultValue?.ToString(),
            NumberStyles.Float,
            CultureInfo.InvariantCulture,
            out double parsed)
            ? parsed
            : 0.0;
    }
}
