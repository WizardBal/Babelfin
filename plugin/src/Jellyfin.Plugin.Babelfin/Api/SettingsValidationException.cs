using System;

namespace Jellyfin.Plugin.Babelfin.Api;

internal sealed class SettingsValidationException(ApiProblem problem) : Exception(problem.Message)
{
    internal ApiProblem Problem { get; } = problem;
}
