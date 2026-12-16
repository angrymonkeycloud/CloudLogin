namespace AngryMonkey.CloudLogin.Server.Core.Abstractions;

/// <summary>The database behind the repositories. A new one implements this and the repository contracts beside it.</summary>
public interface ICoreDatabase
{
    /// <summary>What it is and where, for the startup log.</summary>
    string Description { get; }

    /// <summary>Creates everything the repositories use. Safe to repeat.</summary>
    Task ProvisionAllAsync(CancellationToken cancellationToken = default);
}
