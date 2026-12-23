using Hisab.Domain;
using Hisab.Infrastructure;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class PasswordHasherTests
{
    [Test]
    public void Hash_then_verify_roundtrips()
    {
        var stored = PasswordHasher.Hash("correct horse battery staple");
        Assert.That(PasswordHasher.Verify("correct horse battery staple", stored), Is.True);
    }

    [Test]
    public void Wrong_password_fails()
    {
        var stored = PasswordHasher.Hash("correct horse battery staple");
        Assert.That(PasswordHasher.Verify("Tr0ub4dor&3", stored), Is.False);
    }

    [Test]
    public void Same_password_hashes_differently_each_time()
    {
        Assert.That(PasswordHasher.Hash("hunter2-hunter2"),
            Is.Not.EqualTo(PasswordHasher.Hash("hunter2-hunter2")));
    }

    [TestCase("")]
    [TestCase("not-a-hash")]
    [TestCase("pbkdf2-sha256$abc$!!$??")]
    [TestCase("bcrypt$600000$AAECAwQFBgcICQoLDA0ODw==$Ms/oN8gYzXCuftK2Widi9r2kFDJEVvo1yIX+IN7OcL8=")]
    public void Malformed_stored_hash_fails_closed(string stored)
    {
        Assert.That(PasswordHasher.Verify("whatever-password", stored), Is.False);
    }
}

[TestFixture]
public class WorkspaceRoleTests
{
    [TestCase("owner", WorkspaceRole.Owner)]
    [TestCase("Finance", WorkspaceRole.Finance)]
    [TestCase(" viewer ", WorkspaceRole.Viewer)]
    public void Parses_known_roles(string value, WorkspaceRole expected)
    {
        Assert.That(WorkspaceRoles.TryParse(value, out var role), Is.True);
        Assert.That(role, Is.EqualTo(expected));
        Assert.That(role.ToDbString(), Is.EqualTo(value.Trim().ToLowerInvariant()));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("admin")]
    public void Rejects_unknown_roles(string? value)
    {
        Assert.That(WorkspaceRoles.TryParse(value, out _), Is.False);
    }

    [Test]
    public void Viewer_is_read_only()
    {
        Assert.That(WorkspaceRole.Viewer.CanWrite(), Is.False);
        Assert.That(WorkspaceRole.Finance.CanWrite(), Is.True);
        Assert.That(WorkspaceRole.Owner.CanWrite(), Is.True);
    }
}
