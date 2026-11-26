using System.Security.AccessControl;
using System.Security.Principal;
using HarnessHub.Application;
using HarnessHub.Application.Decisions;
using HarnessHub.Contracts.Errors;
using HarnessHub.Infrastructure.Decisions;
using Xunit;

namespace HarnessHub.Server.Tests;

public sealed class DecisionSecretProtectorTests : IDisposable
{
    private readonly string root = Path.Combine(
        Path.GetTempPath(), "harnesshub-decision-protector", Guid.NewGuid().ToString("N"));

    private string KeyPath => Path.Combine(root, "keys", "decision-secret.key");

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Protect_round_trips_with_fresh_nonces_and_no_plaintext_leak()
    {
        const string plaintext = "synthetic-decision-api-key-do-not-leak-123456";
        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);

        var first = protector.Protect(providerId, "api_key", plaintext);
        var second = protector.Protect(providerId, "api_key", plaintext);

        Assert.StartsWith("v1.", first, StringComparison.Ordinal);
        Assert.NotEqual(first, second);
        Assert.DoesNotContain(plaintext, first, StringComparison.Ordinal);
        Assert.DoesNotContain(providerId.ToString("D"), first, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(plaintext, protector.Unprotect(providerId, "api_key", first));
        Assert.Equal(plaintext, protector.Unprotect(providerId, "api_key", second));
    }

    [Fact]
    public void Empty_plaintext_round_trips()
    {
        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);

        var ciphertext = protector.Protect(providerId, "api_key", string.Empty);

        Assert.Equal(string.Empty, protector.Unprotect(providerId, "api_key", ciphertext));
    }

    [Fact]
    public void Ciphertext_is_bound_to_provider_and_field()
    {
        var providerId = Guid.NewGuid();
        var otherProvider = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);
        var ciphertext = protector.Protect(providerId, "api_key", "synthetic-secret");

        var wrongField = Assert.Throws<DecisionProviderException>(
            () => protector.Unprotect(providerId, "other_secret", ciphertext));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, wrongField.Code);

        var wrongProvider = Assert.Throws<DecisionProviderException>(
            () => protector.Unprotect(otherProvider, "api_key", ciphertext));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, wrongProvider.Code);
    }

    [Fact]
    public void Tampered_truncated_and_unknown_ciphertexts_are_rejected()
    {
        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);
        var ciphertext = protector.Protect(providerId, "api_key", "synthetic-secret");

        var payload = Convert.FromBase64String(ciphertext["v1.".Length..]);
        payload[^1] ^= 0x5A;
        var tampered = "v1." + Convert.ToBase64String(payload);

        foreach (var invalid in new[]
                 {
                     tampered,
                     ciphertext[..^6],
                     "v2." + ciphertext["v1.".Length..],
                     "v1.",
                     string.Empty
                 })
        {
            var error = Assert.Throws<DecisionProviderException>(
                () => protector.Unprotect(providerId, "api_key", invalid));
            Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, error.Code);
            Assert.DoesNotContain("synthetic-secret", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void Missing_key_file_fails_closed_for_reads_and_is_created_only_for_writes()
    {
        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);

        var missing = Assert.Throws<DecisionProviderException>(
            () => protector.Unprotect(providerId, "api_key", "v1.AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA="));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, missing.Code);
        Assert.Contains("unavailable", missing.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(File.Exists(KeyPath));

        var ciphertext = protector.Protect(providerId, "api_key", "synthetic-secret");
        Assert.True(File.Exists(KeyPath));
        Assert.Equal("synthetic-secret", protector.Unprotect(providerId, "api_key", ciphertext));
    }

    [Fact]
    public void Key_file_is_private_and_reused_by_a_new_protector_instance()
    {
        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);
        var ciphertext = protector.Protect(providerId, "api_key", "synthetic-secret");

        Assert.Equal(64, new FileInfo(KeyPath).Length);
        AssertKeyFileIsPrivate(KeyPath);

        var reopened = new DecisionSecretProtector(KeyPath);
        Assert.Equal("synthetic-secret", reopened.Unprotect(providerId, "api_key", ciphertext));
    }

    [Fact]
    public void Different_key_files_cannot_decrypt_each_other()
    {
        var providerId = Guid.NewGuid();
        var first = new DecisionSecretProtector(Path.Combine(root, "keys-a", "decision.key"));
        var second = new DecisionSecretProtector(Path.Combine(root, "keys-b", "decision.key"));
        var ciphertext = first.Protect(providerId, "api_key", "synthetic-secret");

        var error = Assert.Throws<DecisionProviderException>(
            () => second.Unprotect(providerId, "api_key", ciphertext));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, error.Code);
    }

    [Fact]
    public void Key_file_with_group_or_other_read_access_is_rejected_on_unix()
    {
        if (OperatingSystem.IsWindows()) return;

        var providerId = Guid.NewGuid();
        var protector = new DecisionSecretProtector(KeyPath);
        var ciphertext = protector.Protect(providerId, "api_key", "synthetic-secret");
        File.SetUnixFileMode(KeyPath,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead);

        var reopened = new DecisionSecretProtector(KeyPath);
        var error = Assert.Throws<DecisionProviderException>(
            () => reopened.Unprotect(providerId, "api_key", ciphertext));
        Assert.Equal(BusinessErrorCodes.DecisionProviderConfigError, error.Code);
    }

    [Fact]
    public void Default_key_path_is_outside_the_tenant_data_directory()
    {
        var dataDirectory = Path.Combine(root, "tenant-data");
        var options = new HarnessHubServerOptions { AppDataDirectory = dataDirectory };

        var keyPath = options.ResolveDecisionSecretKeyPath();

        Assert.True(Path.IsPathFullyQualified(keyPath));
        Assert.False(keyPath.StartsWith(
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(dataDirectory)) + Path.DirectorySeparatorChar,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal));
        Assert.StartsWith(
            Path.Combine(root, "harnesshub-decision-keys"),
            keyPath,
            OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    [Fact]
    public void Explicit_key_path_outside_the_data_directory_is_honored()
    {
        var options = new HarnessHubServerOptions
        {
            AppDataDirectory = Path.Combine(root, "tenant-data"),
            DecisionSecretKeyFile = Path.Combine(root, "external-keys", "tenant.key")
        };

        Assert.Equal(
            Path.GetFullPath(Path.Combine(root, "external-keys", "tenant.key")),
            options.ResolveDecisionSecretKeyPath());
    }

    [Fact]
    public void Explicit_key_path_inside_the_data_directory_is_rejected()
    {
        var dataDirectory = Path.Combine(root, "tenant-data");
        var options = new HarnessHubServerOptions
        {
            AppDataDirectory = dataDirectory,
            DecisionSecretKeyFile = Path.Combine(dataDirectory, "decision-secret.key")
        };

        var error = Assert.Throws<InvalidOperationException>(() => options.ResolveDecisionSecretKeyPath());
        Assert.Contains("outside the tenant data directory", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Key_path_for_a_root_data_directory_is_rejected()
    {
        var rootPath = Path.GetPathRoot(Path.GetFullPath(root));
        Assert.NotNull(rootPath);
        var options = new HarnessHubServerOptions { AppDataDirectory = rootPath };

        Assert.Throws<InvalidOperationException>(() => options.ResolveDecisionSecretKeyPath());
    }

    private static void AssertKeyFileIsPrivate(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            var security = new FileInfo(path).GetAccessControl();
            foreach (FileSystemAccessRule rule in security.GetAccessRules(true, true, typeof(SecurityIdentifier)))
            {
                if (rule.AccessControlType != AccessControlType.Allow ||
                    (rule.FileSystemRights & (FileSystemRights.ReadData | FileSystemRights.WriteData)) == 0)
                {
                    continue;
                }

                var sid = (SecurityIdentifier)rule.IdentityReference;
                Assert.False(sid.IsWellKnown(WellKnownSidType.WorldSid));
                Assert.False(sid.IsWellKnown(WellKnownSidType.AuthenticatedUserSid));
                Assert.False(sid.IsWellKnown(WellKnownSidType.BuiltinUsersSid));
            }
        }
        else
        {
            var mode = File.GetUnixFileMode(path);
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        }
    }
}
