using System;

namespace Jellyfin.Plugin.Babelfin.Api;

internal sealed class SettingsConflictException(ApiProblem problem) : Exception(problem.Message)
{
    internal ApiProblem Problem { get; } = problem;
}
