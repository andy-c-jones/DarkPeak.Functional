namespace DarkPeak.Functional.Storage.Tests;

public sealed class StorageKeyShould
{
    [Test]
    [Arguments("a")]
    [Arguments("reports/2026/summary.json")]
    [Arguments("with space/and.dots/.hidden")]
    [Arguments("100%/a#b/c+d=e&f@g~h'i(j)k!l$m,n;o[p]{q}^r")]
    [Arguments("caf\u00e9/\u65e5\u672c\u8a9e/\ud83d\ude00")]
    [Arguments("UPPER/lower")]
    [Arguments("console/nulx.txt.bak/aux1x")]
    public async Task Accept_portable_keys(string value)
    {
        var result = StorageKey.Parse(value);

        await Assert.That(result.IsSuccess).IsTrue();
        await Assert.That(result.GetValueOrThrow().Value).IsEqualTo(value);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments("/leading")]
    [Arguments("trailing/")]
    [Arguments("double//slash")]
    [Arguments(".")]
    [Arguments("a/./b")]
    [Arguments("a/../b")]
    [Arguments("back\\slash")]
    [Arguments("colon:name")]
    [Arguments("star*")]
    [Arguments("question?")]
    [Arguments("quote\"")]
    [Arguments("angle<bracket")]
    [Arguments("pipe|name")]
    [Arguments("tab\tname")]
    [Arguments("nul\0name")]
    [Arguments("trailing.dot./x")]
    [Arguments("trailing space /x")]
    [Arguments("CON")]
    [Arguments("a/nul.txt")]
    [Arguments("a/COM1")]
    [Arguments("a/lpt\u00b9.log")]
    [Arguments("lone\ud800surrogate")]
    public async Task Reject_keys_that_are_unsafe_on_some_provider_or_file_system(string? value)
    {
        var result = StorageKey.Parse(value);

        await Assert.That(result.IsFailure).IsTrue();
        var error = (ValidationError)((Failure<StorageKey, Error>)result).Error;
        await Assert.That(error.Code).IsEqualTo(StorageErrors.InvalidKeyCode);
        await Assert.That(error.Errors!.Values.Single().Single()).IsNotEmpty();
    }

    [Test]
    public async Task Reject_keys_that_are_not_normalized()
    {
        var decomposed = "cafe\u0301";

        await Assert.That(StorageKey.Parse(decomposed).IsFailure).IsTrue();
        await Assert.That(StorageKey.Parse(decomposed.Normalize(System.Text.NormalizationForm.FormC)).IsSuccess).IsTrue();
    }

    [Test]
    public async Task Measure_the_limit_in_utf8_bytes_not_characters()
    {
        var atLimit = new string('a', 1024);
        var multibyteOverLimit = new string('\u00e9', 513);

        await Assert.That(StorageKey.Parse(atLimit.Insert(100, "/").Remove(1023)).IsSuccess).IsTrue();
        await Assert.That(StorageKey.Parse(atLimit + "a").IsFailure).IsTrue();
        await Assert.That(StorageKey.Parse(multibyteOverLimit).IsFailure).IsTrue();
        await Assert.That(StorageKey.Parse(new string('\u00e9', 512)).IsSuccess).IsTrue();
    }

    [Test]
    public async Task Not_apply_provider_specific_limits_when_parsing()
    {
        // Long segments are valid syntax: a local store refuses them when used, Azure and S3 accept them.
        var longSegment = new string('a', 300);

        await Assert.That(StorageKey.Parse(longSegment).IsSuccess).IsTrue();
    }

    [Test]
    public async Task Compare_by_value_and_expose_segments()
    {
        var one = StorageKey.Parse("a/b/c").GetValueOrThrow();
        var two = StorageKey.Parse("a/b/c").GetValueOrThrow();

        await Assert.That(one).IsEqualTo(two);
        await Assert.That(one.Segments.ToArray()).IsEquivalentTo(new[] { "a", "b", "c" });
    }
}

public sealed class StoragePrefixShould
{
    [Test]
    public async Task Treat_nothing_as_the_root()
    {
        await Assert.That(StoragePrefix.Parse(null).GetValueOrThrow().IsRoot).IsTrue();
        await Assert.That(StoragePrefix.Parse("").GetValueOrThrow().IsRoot).IsTrue();
        await Assert.That(StoragePrefix.Root.Value).IsEqualTo("");
    }

    [Test]
    public async Task Normalize_to_a_trailing_slash()
    {
        await Assert.That(StoragePrefix.Parse("a/b").GetValueOrThrow().Value).IsEqualTo("a/b/");
        await Assert.That(StoragePrefix.Parse("a/b/").GetValueOrThrow().Value).IsEqualTo("a/b/");
    }

    [Test]
    [Arguments("/a")]
    [Arguments("a//b")]
    [Arguments("a/../b")]
    [Arguments("a//")]
    [Arguments("co:lon")]
    public async Task Reject_invalid_prefixes(string value)
    {
        await Assert.That(StoragePrefix.Parse(value).IsFailure).IsTrue();
    }

    [Test]
    public async Task Contain_only_keys_on_a_segment_boundary()
    {
        var prefix = StoragePrefix.Parse("a/").GetValueOrThrow();

        await Assert.That(prefix.Contains(StorageKey.Parse("a/x").GetValueOrThrow())).IsTrue();
        await Assert.That(prefix.Contains(StorageKey.Parse("ab/x").GetValueOrThrow())).IsFalse();
        await Assert.That(StoragePrefix.Root.Contains(StorageKey.Parse("anything").GetValueOrThrow())).IsTrue();
    }
}

public sealed class StorageNamingShould
{
    private static readonly StoragePrefix Base = StoragePrefix.Parse("tenant-1/").GetValueOrThrow();

    [Test]
    public async Task Join_the_base_prefix_and_key_and_strip_it_again()
    {
        var key = StorageKey.Parse("reports/a.json").GetValueOrThrow();

        var name = StorageNaming.ToProviderName(Base, key).GetValueOrThrow();
        var back = StorageNaming.FromProviderName(Base, name).GetValueOrThrow();

        await Assert.That(name).IsEqualTo("tenant-1/reports/a.json");
        await Assert.That(back).IsEqualTo(key);
    }

    [Test]
    public async Task Count_the_base_prefix_against_the_key_budget()
    {
        var key = StorageKey.Parse(new string('a', 1020)).GetValueOrThrow();

        var result = StorageNaming.ToProviderName(Base, key);

        var error = (ValidationError)((Failure<string, Error>)result).Error;
        await Assert.That(error.Code).IsEqualTo(StorageErrors.KeyBudgetExceededCode);
        await Assert.That(StorageNaming.ToProviderName(StoragePrefix.Root, key).IsSuccess).IsTrue();
    }

    [Test]
    [Arguments("tenant-1/dir/")]
    [Arguments("tenant-1/a//b")]
    [Arguments("tenant-1/CON")]
    [Arguments("other/a")]
    public async Task Report_names_that_are_not_keys_instead_of_dropping_them(string providerName)
    {
        var result = StorageNaming.FromProviderName(Base, providerName);

        var error = (ValidationError)((Failure<StorageKey, Error>)result).Error;
        await Assert.That(error.Code).IsEqualTo(StorageErrors.UnrepresentableKeyCode);
        await Assert.That(error.Metadata!["providerKey"]).IsEqualTo(providerName);
    }

    [Test]
    public async Task Report_a_folder_marker_by_default_and_skip_only_it_when_asked()
    {
        var reported = StorageListing.ToResult("test", Base, "tenant-1/dir/", 0, DateTimeOffset.UnixEpoch);
        var ignored = StorageListing.ToResult("test", Base, "tenant-1/dir/", 0, DateTimeOffset.UnixEpoch, FolderMarkerHandling.Ignore);
        var withBytes = StorageListing.ToResult("test", Base, "tenant-1/dir/", 5, DateTimeOffset.UnixEpoch, FolderMarkerHandling.Ignore);
        var other = StorageListing.ToResult("test", Base, "tenant-1/a//b", 0, DateTimeOffset.UnixEpoch, FolderMarkerHandling.Ignore);

        await Assert.That(reported!.IsFailure).IsTrue();
        await Assert.That(ignored).IsNull();
        await Assert.That(withBytes!.IsFailure).IsTrue();
        await Assert.That(other!.IsFailure).IsTrue();
    }
}
