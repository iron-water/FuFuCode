using System.Reflection;
using System.Text.Json;
using FuFuCode.Core;
using FuFuCode.Core.Backend;

namespace FuFuCode.Fumo.Tests;

/// <summary>
/// Test-only read/set access to real internal production types. No algorithm is copied:
/// every call invokes the production method or reads the production property.
/// </summary>
internal static class InternalAccess
{
    private static readonly Type NativeEntriesType =
        typeof(NativeSessionCoordinator).Assembly.GetType("FuFuCode.Core.NativeEntries")
        ?? throw new InvalidOperationException("NativeEntries type missing");

    public static List<JsonElement> NativeEntriesBuild(IReadOnlyList<PureAgentMessage> messages, bool stableIds) =>
        (List<JsonElement>)NativeEntriesType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object?[] { messages, stableIds })!;

    public static JsonElement NativeEntriesLeaf(IReadOnlyList<PureAgentMessage> messages, bool stableIds) =>
        (JsonElement)NativeEntriesType.GetMethod("Leaf", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object?[] { messages, stableIds })!;

    public static int NativeEntriesResolveIndex(IReadOnlyList<PureAgentMessage> messages, string entryId) =>
        (int)NativeEntriesType.GetMethod("ResolveIndex", BindingFlags.Public | BindingFlags.Static)!
            .Invoke(null, new object?[] { messages, entryId })!;
}
