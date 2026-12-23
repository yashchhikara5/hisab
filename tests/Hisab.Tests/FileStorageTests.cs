using System.Text;
using Hisab.Domain;
using Hisab.Infrastructure;
using NUnit.Framework;

namespace Hisab.Tests;

[TestFixture]
public class FileStorageTests
{
    private string _root = null!;
    private LocalFileStorage _storage = null!;

    [SetUp]
    public void SetUp()
    {
        _root = Path.Combine(Path.GetTempPath(), "hisab-tests-" + Guid.NewGuid().ToString("N"));
        _storage = new LocalFileStorage(_root);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
    }

    private static MemoryStream Csv(string content) => new(Encoding.UTF8.GetBytes(content));

    [Test]
    public async Task Computes_sha256_while_streaming()
    {
        // Known vector: SHA-256("abc")
        var upload = await _storage.SaveTempAsync(Csv("abc"), maxBytes: 1024);
        Assert.That(upload.Sha256, Is.EqualTo(
            "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"));
        Assert.That(upload.SizeBytes, Is.EqualTo(3));
    }

    [Test]
    public async Task Same_content_commits_to_same_key_and_keeps_one_copy()
    {
        var workspace = Guid.NewGuid();
        var first = await _storage.SaveTempAsync(Csv("a,b\n1,2\n"), 1024);
        var second = await _storage.SaveTempAsync(Csv("a,b\n1,2\n"), 1024);

        var key1 = _storage.Commit(first, workspace);
        var key2 = _storage.Commit(second, workspace);

        Assert.That(key2, Is.EqualTo(key1));
        Assert.That(key1, Is.EqualTo($"{workspace}/{first.Sha256}.csv"));
        Assert.That(Directory.GetFiles(_root, "*.csv", SearchOption.AllDirectories), Has.Length.EqualTo(1));
    }

    [Test]
    public async Task Different_workspaces_get_separate_copies()
    {
        var a = await _storage.SaveTempAsync(Csv("a,b\n1,2\n"), 1024);
        var b = await _storage.SaveTempAsync(Csv("a,b\n1,2\n"), 1024);
        Assert.That(_storage.Commit(a, Guid.NewGuid()),
            Is.Not.EqualTo(_storage.Commit(b, Guid.NewGuid())));
    }

    [Test]
    public void Oversize_upload_throws_and_leaves_no_temp_file()
    {
        Assert.ThrowsAsync<FileTooLargeException>(
            async () => await _storage.SaveTempAsync(Csv(new string('x', 2048)), maxBytes: 1024));
        var tempDir = Path.Combine(_root, ".tmp");
        var leftovers = Directory.Exists(tempDir) ? Directory.GetFiles(tempDir) : Array.Empty<string>();
        Assert.That(leftovers, Is.Empty);
    }
}

[TestFixture]
public class SourceTypeTests
{
    [TestCase("gateway_settlement", SourceType.GatewaySettlement)]
    [TestCase("Bank_Statement", SourceType.BankStatement)]
    [TestCase(" orders ", SourceType.Orders)]
    public void Parses_known_source_types(string value, SourceType expected)
    {
        Assert.That(SourceTypes.TryParse(value, out var type), Is.True);
        Assert.That(type, Is.EqualTo(expected));
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("settlements")]
    public void Rejects_unknown_source_types(string? value)
    {
        Assert.That(SourceTypes.TryParse(value, out _), Is.False);
    }
}
