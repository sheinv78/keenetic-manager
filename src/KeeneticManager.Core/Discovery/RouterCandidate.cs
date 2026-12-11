namespace KeeneticManager.Core.Discovery;

public sealed record RouterCandidate(Uri Address, IReadOnlyList<string> Sources);
