using System.Diagnostics;
using System.Net;
using System.Text;
using JsyOs.Core.Models;
using JsyOs.Core.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class MicrosoftResolversTests
{
    [Fact]
    public void MctProductsXmlResolver_ParsesXml_AndPopulatesGlobalAndChinaEdgeMirrors()
    {
        using var scope = new TempTestScope(nameof(MctProductsXmlResolver_ParsesXml_AndPopulatesGlobalAndChinaEdgeMirrors));
        string sha1 = "0123456789abcdef0123456789abcdef01234567";
        string sha256 = new string('a', 64);

        string xml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="26H2">
                  <PublishedMedia>
                    <Files>
                      <File id="win11-x64-zhcn">
                        <FileName>26300.1.Windows11_x64_zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>4512345678</Size>
                        <Sha1>{sha1}</Sha1>
                        <Sha256>{sha256}</Sha256>
                        <FilePath>https://software-static.download.prss.microsoft.com/dbazure/988969d5-f34g-4e03-ac9d-1f9786c6674f/26300.1.Windows11_x64_zh-cn.esd</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        var resolver = new MctProductsXmlResolver(log: scope.Log);
        var candidates = resolver.ParseProductsXml(xml);

        Assert.Single(candidates);
        var c = candidates[0];
        Assert.Equal("win11-x64-zhcn", c.Id);
        Assert.Equal("x64", c.Architecture);
        Assert.Equal("zh-cn", c.Language);
        Assert.Equal("Professional", c.Edition);
        Assert.Equal("26H2", c.Version);
        Assert.Equal(DownloadSourceKind.MctProductsXml, c.SourceKind);
        Assert.Equal(4512345678L, c.ExpectedSizeBytes);
        Assert.Equal(sha1, c.ExpectedSha1);
        Assert.Equal(sha256, c.ExpectedSha256);
        Assert.Contains(c.MirrorUrls, u => u.Contains("software-static.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(c.MirrorUrls, u => u.Contains("software.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task MctProductsXmlResolver_ExtractsCabResponse_AndCleansWorkspaceTmp()
    {
        using var scope = new TempTestScope(nameof(MctProductsXmlResolver_ExtractsCabResponse_AndCleansWorkspaceTmp));

        string xmlPath = scope.SubPath("products.xml");
        string cabPath = scope.SubPath("products.cab");
        string xml = """
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="24H2">
                  <PublishedMedia>
                    <Files>
                      <File id="win11-cab-test">
                        <FileName>26100.1742.x64.zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Home</Edition>
                        <Size>123456789</Size>
                        <Sha1>abcdef0123456789abcdef0123456789abcdef01</Sha1>
                        <FilePath>https://software.download.prss.microsoft.com/test/26100.1742.x64.zh-cn.esd</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;
        await File.WriteAllTextAsync(xmlPath, xml, new UTF8Encoding(false));

        string makecab = Path.Combine(Environment.SystemDirectory, "makecab.exe");
        var psi = new ProcessStartInfo
        {
            FileName = makecab,
            Arguments = $"\"{xmlPath}\" \"{cabPath}\"",
            WorkingDirectory = scope.RootDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using (var proc = Process.Start(psi)!)
        {
            await proc.WaitForExitAsync();
            Assert.Equal(0, proc.ExitCode);
        }

        byte[] cabBytes = await File.ReadAllBytesAsync(cabPath);
        Assert.True(cabBytes.Length > 4 && cabBytes[0] == (byte)'M' && cabBytes[1] == (byte)'S' && cabBytes[2] == (byte)'C' && cabBytes[3] == (byte)'F');

        var handler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new ByteArrayContent(cabBytes)
        });

        var resolver = new MctProductsXmlResolver(handler, scope.Log);
        var candidates = await resolver.FetchCatalogAsync("https://mock.microsoft.local/products.cab");

        Assert.Single(candidates);
        Assert.Equal("win11-cab-test", candidates[0].Id);
        Assert.Equal(123456789L, candidates[0].ExpectedSizeBytes);
        Assert.Contains(candidates[0].MirrorUrls, u => u.Contains("software-static.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));

        string tmpRoot = Path.Combine(AppPaths.DefaultWorkspaceDir, "tmp");
        if (Directory.Exists(tmpRoot))
        {
            Assert.Empty(Directory.GetDirectories(tmpRoot, "mct_*"));
        }
    }

    [Fact]
    public async Task MicrosoftIsoApiResolver_ResolvesEditionsSkusAndDownloadLinks_AndDegradesGracefullyOn403()
    {
        using var scope = new TempTestScope(nameof(MicrosoftIsoApiResolver_ResolvesEditionsSkusAndDownloadLinks_AndDegradesGracefullyOn403));
        string expectedSha256 = "b1c2d3e4f5a60718293a4b5c6d7e8f90112233445566778899aabbccddeeff00";

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/software-download/windows11", StringComparison.OrdinalIgnoreCase))
            {
                return HtmlResponse("""
                    <html><body>
                      <select id="product-edition">
                        <option value="">Select edition</option>
                        <option value="3113">Windows 11 (multi-edition ISO for x64 devices)</option>
                      </select>
                    </body></html>
                    """);
            }

            if (url.Contains("action=getskuinformationbyproductedition", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("sessionId=", url, StringComparison.OrdinalIgnoreCase);
                Assert.Contains("productEditionId=3113", url, StringComparison.OrdinalIgnoreCase);
                return HtmlResponse("""
                    <select id="product-languages">
                      <option value='{"id":"19548","language":"Chinese (Simplified)"}'>Chinese (Simplified)</option>
                      <option value='{"id":"19549","language":"English (United States)"}'>English (United States)</option>
                    </select>
                    """);
            }

            if (url.Contains("action=GetProductDownloadLinksBySku", StringComparison.OrdinalIgnoreCase))
            {
                Assert.Contains("skuId=19548", url, StringComparison.OrdinalIgnoreCase);
                return HtmlResponse($"""
                    <div>
                      <a href="https://software.download.prss.microsoft.com/pr/Win11_24H2_Chinese_Simplified_x64.iso?t=tok1&amp;e=999">Win11_24H2_Chinese_Simplified_x64.iso (64-bit)</a>
                      <table>
                        <tr><th>Product</th><th>SHA-256</th></tr>
                        <tr><td>64-bit Chinese (Simplified)</td><td>{expectedSha256.ToUpperInvariant()}</td></tr>
                      </table>
                    </div>
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var resolver = new MicrosoftIsoApiResolver(handler, scope.Log);
        var editions = await resolver.QueryAvailableEditionsAsync("windows11", "Chinese (Simplified)");

        Assert.Single(editions);
        Assert.Equal("3113:19548", editions[0].Id);
        Assert.Equal(DownloadSourceKind.MicrosoftIsoApi, editions[0].SourceKind);
        Assert.Equal("Chinese (Simplified)", editions[0].Language);

        var direct = await resolver.ResolveDirectLinkAsync("3113", "19548", "Chinese (Simplified)");
        Assert.NotNull(direct);
        Assert.Equal(expectedSha256, direct!.ExpectedSha256);
        Assert.Single(direct.MirrorUrls);
        Assert.Equal("https://software.download.prss.microsoft.com/pr/Win11_24H2_Chinese_Simplified_x64.iso?t=tok1&e=999", direct.MirrorUrls[0]);

        // WAF / 403 graceful degradation
        var wafHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var wafResolver = new MicrosoftIsoApiResolver(wafHandler, scope.Log);
        var wafEditions = await wafResolver.QueryAvailableEditionsAsync("windows11");
        var wafDirect = await wafResolver.ResolveDirectLinkAsync("3113", "19548");
        Assert.Empty(wafEditions);
        Assert.Null(wafDirect);
    }

    [Fact]
    public async Task UupDumpResolver_SearchesBuildsAndGetsFiles_GracefullyHandlesServerErrors()
    {
        using var scope = new TempTestScope(nameof(UupDumpResolver_SearchesBuildsAndGetsFiles_GracefullyHandlesServerErrors));

        var handler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/listid.php", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""
                    {
                      "response": {
                        "apiVersion": "1.20.0",
                        "builds": [
                          {
                            "uuid": "c45f8f94-1111-2222-3333-444455556666",
                            "title": "Windows 11, version 24H2 (26100.2605) amd64",
                            "build": "26100.2605",
                            "arch": "amd64",
                            "created": 1733800000
                          }
                        ]
                      }
                    }
                    """);
            }

            if (url.Contains("/get.php", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""
                    {
                      "response": {
                        "updateTitle": "Windows 11, version 24H2 (26100.2605) amd64",
                        "arch": "amd64",
                        "build": "26100.2605",
                        "files": {
                          "Professional_zh-cn.esd": {
                            "sha1": "1111222233334444555566667777888899990000",
                            "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
                            "size": "2890123456",
                            "url": "https://uup.dl.example.com/Professional_zh-cn.esd"
                          }
                        }
                      }
                    }
                    """);
            }

            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        var resolver = new UupDumpResolver(handler, "https://uup.mock.local", scope.Log);
        var builds = await resolver.SearchBuildsAsync("26100");
        Assert.Single(builds);
        Assert.Equal("c45f8f94-1111-2222-3333-444455556666", builds[0].UpdateId);
        Assert.Equal("26100.2605", builds[0].Build);
        Assert.Equal("amd64", builds[0].Architecture);

        var pkg = await resolver.GetBuildFilesAsync(builds[0].UpdateId, "zh-cn", "professional");
        Assert.Equal("zh-cn", pkg.Language);
        Assert.Equal("professional", pkg.Edition);
        Assert.Single(pkg.Files);
        Assert.Equal("Professional_zh-cn.esd", pkg.Files[0].FileName);
        Assert.Equal(2890123456L, pkg.Files[0].SizeBytes);
        Assert.Equal("1111222233334444555566667777888899990000", pkg.Files[0].Sha1);
        Assert.Equal("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", pkg.Files[0].Sha256);
        Assert.Contains("uupdump.net/get.php", pkg.OneClickPackageUrl);

        // Graceful error handling
        var failingResolver = new UupDumpResolver(
            new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)),
            "https://uup.mock.local",
            scope.Log);
        Assert.Empty(await failingResolver.SearchBuildsAsync("26100"));
        var emptyPkg = await failingResolver.GetBuildFilesAsync("missing-id");
        Assert.Empty(emptyPkg.Files);
    }

    private static HttpResponseMessage HtmlResponse(string html) =>
        new(HttpStatusCode.OK) { Content = new StringContent(html, Encoding.UTF8, "text/html") };

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            return Task.FromResult(responder(request));
        }
    }
}
