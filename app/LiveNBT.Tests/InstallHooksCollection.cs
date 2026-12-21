using Xunit;

namespace LiveNBT.Tests;

/// <summary>
/// Tests that read or swap the process-wide <see cref="LiveNBT.App.Services.InstallHooks"/> hook.
/// One test sets it to null for a moment, so every class that touches it runs in this collection:
/// xunit runs a collection's tests one at a time and, with parallelization disabled, never at the
/// same time as any other collection.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class InstallHooksCollection
{
    public const string Name = "InstallHooks (shared static)";
}
