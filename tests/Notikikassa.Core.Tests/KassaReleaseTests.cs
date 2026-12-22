using System;
using System.IO;
using Notikikassa.Core.Sync;
using Xunit;

public class KassaReleaseTests
{
    [Fact]
    public void Only_newer_fixed_source_and_matching_hash()
    {
        const string hash = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        var current = new Version(1,1,0,0);
        Assert.Null(KassaRelease.Newer("1.1.0 " + hash, current));
        Assert.Null(KassaRelease.Newer("1.0.0 " + hash, current));
        Assert.Throws<InvalidDataException>(() => KassaRelease.Newer("https://example.com " + hash, current));
        var r = KassaRelease.Newer("1.2.0 " + hash, current);
        Assert.Equal("https://github.com/Admiralkz1/notiki-kassa/releases/download/v1.2.0/Notikikassa-Setup.exe", r.Url);
        r.Verify(new MemoryStream(new byte[] { 97, 98, 99 }));
        Assert.Throws<InvalidDataException>(() => r.Verify(new MemoryStream(new byte[] { 1 })));
        var s = new SyncStatus { Registered = true, BaseUrl = KassaRelease.Production };
        Assert.True(KassaRelease.Allowed(s));
        s.Pending = 1;
        Assert.False(KassaRelease.Allowed(s));
        s.Pending = 0;
        s.BaseUrl = "https://crm-dev.notiki.kz";
        Assert.False(KassaRelease.Allowed(s));
    }
}
