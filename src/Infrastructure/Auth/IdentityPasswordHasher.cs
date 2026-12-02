using AxilRep.Application.Auth;
using Microsoft.AspNetCore.Identity;

namespace AxilRep.Infrastructure.Auth;

/// <summary>Password hashing by ASP.NET Core Identity's PasswordHasher (PBKDF2, versioned format, rehash-capable).</summary>
public sealed class IdentityPasswordHasher : IPasswordHasher
{
    private readonly PasswordHasher<object> _hasher = new();
    private static readonly object Subject = new();

    public string Hash(string password) => _hasher.HashPassword(Subject, password);

    public bool Verify(string hash, string password) =>
        _hasher.VerifyHashedPassword(Subject, hash, password) != PasswordVerificationResult.Failed;
}
