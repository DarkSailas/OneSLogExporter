using System.Globalization;
using System.Linq.Expressions;
using OneSLogExporter.Core.Models;

namespace OneSLogExporter.Gui;

internal sealed record LogField<T>(string Name, string Label, Type ValueType, Func<T, object?> GetValue)
{
    public override string ToString() => Label == Name ? Name : $"{Label} · {Name}";
}

internal static class LogFieldFilters<T>
{
    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    public static LogField<T>[] Fields { get; } = BuildFields();

    private static LogField<T>[] BuildFields()
    {
        var labels = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Id"] = "Идентификатор", ["Date"] = "Дата и время", ["DateFormatted"] = "Дата (текст)",
            ["Event"] = "Событие", ["User"] = "Пользователь", ["UserUuid"] = "UUID пользователя",
            ["App"] = "Приложение", ["AppTypeName"] = "Тип приложения", ["Importance"] = "Важность",
            ["ProcessName"] = "Процесс", ["ProcessId"] = "PID", ["OSThread"] = "Поток ОС",
            ["ExecutionStatus"] = "Статус", ["IsActiveOperation"] = "Операция выполняется",
            ["Duration"] = "Длительность (мкс)", ["DurationMs"] = "Длительность (мс)",
            ["DurationSec"] = "Длительность (с)", ["DurationFormatted"] = "Длительность (текст)",
            ["Context"] = "Контекст", ["Descr"] = "Описание ошибки", ["Sql"] = "SQL",
            ["Comment"] = "Комментарий", ["Meta"] = "Метаданные", ["Data"] = "Данные",
            ["DataPresentation"] = "Представление данных", ["Server"] = "Сервер",
            ["Session"] = "Сеанс", ["SessionId"] = "Сеанс", ["Computer"] = "Компьютер",
            ["FileName"] = "Имя файла", ["FileSize"] = "Размер файла (байт)",
            ["FileSizeFormatted"] = "Размер файла (текст)", ["Tran"] = "Транзакция",
            ["TransactionDate"] = "Дата транзакции", ["TransactionNumber"] = "Номер транзакции",
            ["TranStatusText"] = "Статус транзакции", ["Port"] = "Порт", ["AddPort"] = "Доп. порт",
            ["Connection"] = "Соединение", ["ConnectId"] = "ID соединения", ["ClientId"] = "ID клиента",
            ["Level"] = "Уровень", ["Method"] = "Метод HTTP", ["Url"] = "URL",
            ["Locks"] = "Блокировки", ["Rows"] = "Количество строк", ["RepeatCount"] = "Повторы",
            ["InBytes"] = "Входящий трафик (байт)", ["OutBytes"] = "Исходящий трафик (байт)",
            ["Properties"] = "Свойство 1С (выберите или введите ключ)"
        };

        var doc = Expression.Parameter(typeof(T), "doc");
        return typeof(T).GetProperties()
            .Where(p => p.GetMethod is not null && p.GetIndexParameters().Length == 0)
            .Select(p => new LogField<T>(p.Name, labels.GetValueOrDefault(p.Name, p.Name),
                Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType,
                Expression.Lambda<Func<T, object?>>(
                    Expression.Convert(Expression.Property(doc, p), typeof(object)), doc).Compile()))
            .OrderBy(f => f.Label, StringComparer.Create(Russian, true))
            .ToArray();
    }

    public static Func<T, bool>[] CompileRules(IEnumerable<LogFieldRule>? rules)
    {
        if (rules is null) return [];
        var predicates = new List<Func<T, bool>>();
        foreach (var rule in rules)
        {
            if (TryCompile(rule, out var predicate, out _)) predicates.Add(predicate);
        }
        return predicates.ToArray();
    }

    public static bool TryCompile(LogFieldRule rule, out Func<T, bool> predicate, out string error)
    {
        predicate = null!;
        var field = Fields.FirstOrDefault(f => string.Equals(f.Name, rule.Field, StringComparison.OrdinalIgnoreCase));
        if (field is null)
        {
            error = "Выберите поле из списка.";
            return false;
        }

        var operation = rule.Operation;
        if (!Enum.IsDefined(operation))
        {
            error = "Выберите условие.";
            return false;
        }

        var getValue = field.GetValue;
        var valueType = field.ValueType;
        if (valueType == typeof(Dictionary<string, string>))
        {
            var key = rule.Key?.Trim();
            if (string.IsNullOrEmpty(key))
            {
                error = "Выберите или введите ключ свойства 1С.";
                return false;
            }

            getValue = doc => field.GetValue(doc) is Dictionary<string, string> entries
                ? entries.GetValueOrDefault(key)
                : null;
            valueType = typeof(string);
        }

        var search = rule.Value?.Trim() ?? "";
        var requiresValue = operation is not (LogFieldOperation.Empty or LogFieldOperation.NotEmpty);
        if (requiresValue && search.Length == 0)
        {
            error = "Введите значение.";
            return false;
        }

        var ordered = operation is LogFieldOperation.AtLeast or LogFieldOperation.AtMost;
        var comparable = valueType == typeof(DateTime) || valueType == typeof(int) ||
            valueType == typeof(long) || valueType == typeof(double);
        IComparable? expected = null;

        if (ordered && !comparable)
        {
            error = "Условия «Не меньше» и «Не больше» доступны для дат и чисел.";
            return false;
        }

        if (comparable && (ordered || operation is LogFieldOperation.Equals or LogFieldOperation.NotEquals))
        {
            expected = ParseComparable(valueType, search);
            if (expected is null)
            {
                error = valueType == typeof(DateTime)
                    ? "Введите дату, например 12.12.2026 15:30."
                    : "Введите число.";
                return false;
            }
        }

        error = "";
        predicate = doc =>
        {
            var value = getValue(doc);
            if (expected is not null)
            {
                if (value is not IComparable actual)
                    return operation == LogFieldOperation.NotEquals;
                var comparison = actual.CompareTo(expected);
                return operation switch
                {
                    LogFieldOperation.Equals => comparison == 0,
                    LogFieldOperation.NotEquals => comparison != 0,
                    LogFieldOperation.AtLeast => comparison >= 0,
                    LogFieldOperation.AtMost => comparison <= 0,
                    _ => false
                };
            }

            var text = value switch
            {
                bool flag => flag ? "да" : "нет",
                IFormattable formatted => formatted.ToString(null, Russian),
                _ => value?.ToString()
            };
            return operation switch
            {
                LogFieldOperation.Contains => text?.Contains(search, StringComparison.OrdinalIgnoreCase) == true,
                LogFieldOperation.NotContains => text?.Contains(search, StringComparison.OrdinalIgnoreCase) != true,
                LogFieldOperation.Equals => string.Equals(text, search, StringComparison.OrdinalIgnoreCase),
                LogFieldOperation.NotEquals => !string.Equals(text, search, StringComparison.OrdinalIgnoreCase),
                LogFieldOperation.Empty => string.IsNullOrWhiteSpace(text),
                LogFieldOperation.NotEmpty => !string.IsNullOrWhiteSpace(text),
                _ => false
            };
        };
        return true;
    }

    private static IComparable? ParseComparable(Type type, string text)
    {
        if (type == typeof(DateTime))
        {
            if (DateTime.TryParse(text, Russian, DateTimeStyles.AllowWhiteSpaces, out var date) ||
                DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AllowWhiteSpaces, out date))
                return date;
        }
        else if (type == typeof(double))
        {
            if (double.TryParse(text.Replace(',', '.'), NumberStyles.Float, CultureInfo.InvariantCulture, out var number))
                return number;
        }
        else if (type == typeof(int) && int.TryParse(text, NumberStyles.Integer, Russian, out var integer))
            return integer;
        else if (type == typeof(long) && long.TryParse(text, NumberStyles.Integer, Russian, out var largeInteger))
            return largeInteger;

        return null;
    }
}
