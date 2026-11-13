using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Jellyfin.Plugin.Babelfin;
using Xunit;
using Xunit.Sdk;

[assembly: Babelfin.Engine.Tests.StaticStateGuard]

namespace Babelfin.Engine.Tests;

/// <summary>
/// The one collection for tests that set Babelfin's process-wide state (<see cref="Plugin.Instance"/>, <see cref="Plugin.Services"/>
/// and the statics the shared test host resets). xUnit runs a collection with parallelization disabled on its own, after every
/// parallel collection has finished, so these tests never overlap each other or a parallel test.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ProcessGlobalsCollection
{
    /// <summary>The collection's name, as test classes name it in <see cref="CollectionAttribute"/>.</summary>
    public const string Name = "Babelfin process globals";
}

/// <summary>
/// Checks, before and after every test that runs in parallel with others, that no plugin instance and no service provider is
/// installed. Parallel tests assume both are null (code under test reads them); a test that sets them belongs in a collection with
/// parallelization disabled (<see cref="ProcessGlobalsCollection"/>), where this check does not apply.
/// </summary>
[AttributeUsage(AttributeTargets.Assembly | AttributeTargets.Class | AttributeTargets.Method, AllowMultiple = false)]
public sealed class StaticStateGuardAttribute : BeforeAfterTestAttribute
{
    // Names of the collections declared with DisableParallelization = true, read the way xUnit reads them (the named argument).
    private static readonly Lazy<HashSet<string>> SerialCollections = new(() => FindSerialCollections(typeof(StaticStateGuardAttribute).Assembly));

    /// <inheritdoc />
    public override void Before(MethodInfo methodUnderTest) => Check(methodUnderTest, "before");

    /// <inheritdoc />
    public override void After(MethodInfo methodUnderTest) => Check(methodUnderTest, "after");

    /// <summary>Whether a test class runs in parallel with other classes (it is not in a collection with parallelization disabled).</summary>
    /// <param name="testClass">The test class.</param>
    /// <returns>True when the class runs in the parallel phase.</returns>
    internal static bool RunsInParallel(Type testClass)
    {
        var name = CollectionName(testClass);
        return name is null || !SerialCollections.Value.Contains(name);
    }

    private static void Check(MethodInfo methodUnderTest, string when)
    {
        var testClass = methodUnderTest.ReflectedType ?? methodUnderTest.DeclaringType;
        if (testClass is null || !RunsInParallel(testClass))
        {
            return;
        }

        var problems = new List<string>(2);
        if (Plugin.Instance is not null)
        {
            problems.Add("Plugin.Instance is set");
        }

        if (Plugin.Services is not null)
        {
            problems.Add("Plugin.Services is set");
        }

        if (problems.Count > 0)
        {
            throw new XunitException(
                $"Static state guard: {string.Join(" and ", problems)} {when} {testClass.FullName}.{methodUnderTest.Name}, which runs in parallel with other tests. "
                + $"A test that sets process-wide state belongs in the \"{ProcessGlobalsCollection.Name}\" collection and must restore it before it ends.");
        }
    }

    // Only the class's own attribute, as xUnit reads it; a class without one is in its own parallel collection.
    private static string? CollectionName(Type testClass)
        => testClass.GetCustomAttributesData()
            .FirstOrDefault(data => data.AttributeType == typeof(CollectionAttribute))?
            .ConstructorArguments.Select(argument => argument.Value).OfType<string>().FirstOrDefault();

    private static HashSet<string> FindSerialCollections(Assembly assembly)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var type in assembly.GetTypes())
        {
            foreach (var data in type.GetCustomAttributesData().Where(data => data.AttributeType == typeof(CollectionDefinitionAttribute)))
            {
                var name = data.ConstructorArguments.Select(argument => argument.Value).OfType<string>().FirstOrDefault();
                var serial = data.NamedArguments.Any(argument => argument.MemberName == nameof(CollectionDefinitionAttribute.DisableParallelization)
                    && argument.TypedValue.Value is true);
                if (name is not null && serial)
                {
                    names.Add(name);
                }
            }
        }

        return names;
    }
}
