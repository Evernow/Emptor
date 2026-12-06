using System.Reflection;
using Emptor.Testing;

namespace Emptor.Tests;

/// <summary>
/// The CI-only general tests: each catches a class of bug, never one hand-picked case. Every static class in
/// Emptor.Tests.General with a static Tests() method returning IEnumerable&lt;SelfTest&gt; is picked up.
/// </summary>
internal static class GeneralTests
{
    public static IEnumerable<SelfTest> All()
        => typeof(GeneralTests).Assembly.GetTypes()
            .Where(t => t.Namespace == "Emptor.Tests.General" && t.IsAbstract && t.IsSealed)
            .Select(t => t.GetMethod("Tests", BindingFlags.Public | BindingFlags.Static, Type.EmptyTypes))
            .Where(m => m is not null && m.ReturnType == typeof(IEnumerable<SelfTest>))
            .OrderBy(m => m!.DeclaringType!.Name, StringComparer.Ordinal)
            .SelectMany(m => (IEnumerable<SelfTest>)m!.Invoke(null, null)!);

    public static SelfTest T(string area, string name, Action<TestContext> body, string description = "")
        => new()
        {
            Area = area, Name = name, Description = description, Kind = TestKind.Offline, Pure = true,
            Timeout = TimeSpan.FromSeconds(120),
            Body = ctx => { body(ctx); return Task.CompletedTask; },
        };
}
