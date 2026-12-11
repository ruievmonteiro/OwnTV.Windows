using System.Reflection;
using Microsoft.Data.Sqlite;
using OwnTV.Infrastructure.Storage.Mobile;

namespace OwnTV.Infrastructure.Storage.Tests;

/// <summary>
/// Calls every Mobile DAO method once against an empty, fully migrated schema and fails on any SQL
/// error: missing table/column/function, syntax error, insufficient parameters, ambiguous name.
/// Data-dependent outcomes (foreign key, uniqueness, NOT NULL on an invented row, argument
/// validation on empty input) are out of scope; method-level query tests are separate.
/// </summary>
public sealed class MobileDaoSurfaceSmokeTests
{
    private static readonly string[] SqlErrorMarkers =
    [
        "no such column",
        "no such table",
        "no such function",
        "syntax error",
        "unrecognized token",
        "Insufficient parameters",
        "ambiguous column name",
        "misuse of",
        "no such savepoint",
        "no such collation",
    ];

    [Fact]
    public async Task EveryDaoMethod_PreparesAgainstTheV57Schema()
    {
        using var temp = await TempMobileDatabase.CreateAsync();
        await using var connection = await temp.Database.OpenAsync();

        var daoTypes = typeof(MobileDatabase).Assembly
            .GetTypes()
            .Where(t => t.IsPublic && t.IsAbstract && t.IsSealed && t.Name.EndsWith("Dao", StringComparison.Ordinal))
            .OrderBy(t => t.Name, StringComparer.Ordinal)
            .ToArray();

        Assert.NotEmpty(daoTypes);

        var failures = new List<string>();
        var invoked = 0;

        foreach (var type in daoTypes)
        {
            var methods = type
                .GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Where(m => m.Name.EndsWith("Async", StringComparison.Ordinal))
                .OrderBy(m => m.Name, StringComparer.Ordinal);

            foreach (var method in methods)
            {
                invoked++;
                var args = BuildArguments(method.GetParameters(), connection);
                if (args is null)
                {
                    failures.Add($"{type.Name}.{method.Name}: unsupported parameter type");
                    continue;
                }

                try
                {
                    var result = method.Invoke(null, args);
                    if (result is Task task)
                    {
                        await task;
                    }
                }
                catch (Exception ex)
                {
                    var text = ex.ToString();
                    var innerSqlite = Unwrap<SqliteException>(ex);
                    var message = innerSqlite?.Message ?? ex.Message;
                    var fullText = message + "\n" + text;

                    if (SqlErrorMarkers.Any(marker => fullText.Contains(marker, StringComparison.OrdinalIgnoreCase)))
                    {
                        failures.Add($"{type.Name}.{method.Name}: {message}");
                    }
                }
            }
        }

        Assert.True(invoked > 500, $"Only {invoked} methods were invoked.");
        Assert.True(failures.Count == 0, "SQL errors:\n" + string.Join("\n", failures));
    }

    private static object?[]? BuildArguments(ParameterInfo[] parameters, SqliteConnection connection)
    {
        var args = new object?[parameters.Length];
        for (var i = 0; i < parameters.Length; i++)
        {
            var value = MakeArgument(parameters[i], connection);
            if (value is null && !parameters[i].IsOptional)
            {
                return null;
            }

            args[i] = value;
        }

        return args;
    }

    private static object? MakeArgument(ParameterInfo parameter, SqliteConnection connection)
    {
        var type = parameter.ParameterType;
        var name = parameter.Name ?? string.Empty;

        if (parameter.IsOptional && name == "ct")
        {
            return parameter.DefaultValue;
        }

        if (type == typeof(SqliteConnection))
        {
            return connection;
        }

        if (type == typeof(CancellationToken))
        {
            return default(CancellationToken);
        }

        if (type == typeof(long))
        {
            return 1L;
        }

        if (type == typeof(int))
        {
            return 1;
        }

        if (type == typeof(bool))
        {
            return false;
        }

        if (type == typeof(string))
        {
            return "x";
        }

        if (type == typeof(long?))
        {
            return 1L;
        }

        if (type == typeof(int?))
        {
            return 1;
        }

        if (type == typeof(bool?))
        {
            return false;
        }

        if (type.IsEnum)
        {
            return Enum.GetValues(type).GetValue(0);
        }

        var nullableInner = Nullable.GetUnderlyingType(type);
        if (nullableInner?.IsEnum == true)
        {
            return Enum.GetValues(nullableInner).GetValue(0);
        }

        if (type.IsGenericType)
        {
            var generic = type.GetGenericTypeDefinition();
            if (generic == typeof(IReadOnlyList<>) ||
                generic == typeof(List<>) ||
                generic == typeof(IList<>) ||
                generic == typeof(IEnumerable<>) ||
                generic == typeof(IReadOnlyCollection<>) ||
                generic == typeof(ICollection<>))
            {
                var elementType = type.GetGenericArguments()[0];
                var element = MakeArgument(elementType);
                var list = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(elementType))!;
                list.Add(element);
                return list;
            }
        }

        if (type.IsClass && type != typeof(string))
        {
            var instance = Activator.CreateInstance(type);
            FillStringProperties(instance);
            return instance;
        }

        return null;
    }

    private static object? MakeArgument(Type type)
    {
        if (type == typeof(long))
        {
            return 1L;
        }

        if (type == typeof(int))
        {
            return 1;
        }

        if (type == typeof(string))
        {
            return "x";
        }

        if (type == typeof(bool))
        {
            return false;
        }

        if (type.IsEnum)
        {
            return Enum.GetValues(type).GetValue(0);
        }

        var instance = type.IsClass ? Activator.CreateInstance(type) : null;
        FillStringProperties(instance);
        return instance;
    }

    private static void FillStringProperties(object? instance)
    {
        if (instance is null)
        {
            return;
        }

        foreach (var property in instance.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            if (property.PropertyType == typeof(string) && property.CanWrite && property.GetValue(instance) is null)
            {
                property.SetValue(instance, "x");
            }
        }
    }

    private static T? Unwrap<T>(Exception exception)
        where T : Exception
    {
        for (Exception? current = exception; current is not null; current = current.InnerException)
        {
            if (current is T match)
            {
                return match;
            }
        }

        return null;
    }
}
