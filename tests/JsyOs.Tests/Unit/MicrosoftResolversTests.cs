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

    [Fact]
    public void MctProductsXmlResolver_BuildMirrorUrls_RestrictsFileStreamingMirrors_AndPreservesPrssSynthesis()
    {
        using var scope = new TempTestScope(nameof(MctProductsXmlResolver_BuildMirrorUrls_RestrictsFileStreamingMirrors_AndPreservesPrssSynthesis));

        const string deliveryUrl = "http://dl.delivery.mp.microsoft.com/filestreamingservice/files/12345678-1234-1234-1234-1234567890ab/26100.1742.x64.zh-cn.esd";
        string deliveryXml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="24H2">
                  <PublishedMedia>
                    <Files>
                      <File id="win11-delivery-zhcn">
                        <FileName>26100.1742.x64.zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>4600000000</Size>
                        <Sha1>0123456789abcdef0123456789abcdef01234567</Sha1>
                        <FilePath>{deliveryUrl}</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        var resolver = new MctProductsXmlResolver(log: scope.Log);
        var deliveryCandidates = resolver.ParseProductsXml(deliveryXml);
        var delivery = Assert.Single(deliveryCandidates);

        var singleUrl = Assert.Single(delivery.MirrorUrls);
        Assert.Equal(deliveryUrl, singleUrl);
        Assert.DoesNotContain(delivery.MirrorUrls, u => u.Contains("tlu.dl.delivery.mp.microsoft.com", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(delivery.MirrorUrls, u => u.StartsWith("https://", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(delivery.MirrorUrls, u => u.Contains("software-static.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(delivery.MirrorUrls, u => u.Contains("software.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));

        // Non-filestreaming PRSS URL keeps cross-CDN synthesis
        const string prssUrl = "https://software-static.download.prss.microsoft.com/dbazure/988969d5/Win11_24H2_Chinese_Simplified_x64.iso";
        string prssXml = $"""
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="24H2">
                  <PublishedMedia>
                    <Files>
                      <File id="win11-prss-zhcn">
                        <FileName>Win11_24H2_Chinese_Simplified_x64.iso</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>5200000000</Size>
                        <FilePath>{prssUrl}</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        var prssCandidate = Assert.Single(resolver.ParseProductsXml(prssXml));
        Assert.Equal(prssUrl, prssCandidate.MirrorUrls[0]);
        Assert.Contains(prssCandidate.MirrorUrls, u => u.Contains("software.download.prss.microsoft.com", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(prssCandidate.MirrorUrls, u => u.Contains("dl.delivery.mp.microsoft.com", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task OnlineImageResolver_ResolvesMctCatalogItemsWithHonestFallback_HandlesWafIsoFallback_AndSeparatesMultiFileUup()
    {
        using var scope = new TempTestScope(nameof(OnlineImageResolver_ResolvesMctCatalogItemsWithHonestFallback_HandlesWafIsoFallback_AndSeparatesMultiFileUup));

        const string win11MctXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="25H2">
                  <PublishedMedia>
                    <Files>
                      <File id="mct-win11-25h2-pro-zhcn">
                        <FileName>26200.5001.250901-1200.ge_release_svc_refresh_CLIENTCONSUMER_RET_x64FRE_zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>4712345678</Size>
                        <Sha1>aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa</Sha1>
                        <FilePath>http://dl.delivery.mp.microsoft.com/filestreamingservice/files/11111111-1111-1111-1111-111111111111/26200.5001.x64.zh-cn.esd</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        const string win10MctXml = """
            <?xml version="1.0" encoding="utf-8"?>
            <MCT>
              <Catalogs>
                <Catalog version="22H2">
                  <PublishedMedia>
                    <Files>
                      <File id="mct-win10-22h2-pro-zhcn">
                        <FileName>19045.5011.241001-1000.vb_release_svc_refresh_CLIENTCONSUMER_RET_x64FRE_zh-cn.esd</FileName>
                        <LanguageCode>zh-cn</LanguageCode>
                        <Architecture>amd64</Architecture>
                        <Edition>Professional</Edition>
                        <Size>3812345678</Size>
                        <Sha1>bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb</Sha1>
                        <FilePath>http://dl.delivery.mp.microsoft.com/filestreamingservice/files/22222222-2222-2222-2222-222222222222/19045.5011.x64.zh-cn.esd</FilePath>
                      </File>
                    </Files>
                  </PublishedMedia>
                </Catalog>
              </Catalogs>
            </MCT>
            """;

        var mctHandler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("LinkId=2156292", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(win11MctXml, Encoding.UTF8, "application/xml") };
            }
            if (url.Contains("LinkId=841361", StringComparison.OrdinalIgnoreCase))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(win10MctXml, Encoding.UTF8, "application/xml") };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var wafIsoHandler = new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.Forbidden));
        var multiFileUupHandler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/listid.php", StringComparison.OrdinalIgnoreCase))
            {
                return JsonResponse("""
                    {
                      "response": {
                        "builds": [
                          {
                            "uuid": "uup-26h2-multi",
                            "title": "Windows 11 26H2 (26300.1) amd64",
                            "build": "26300.1",
                            "arch": "amd64",
                            "created": 1760000000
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
                        "updateTitle": "Windows 11 26H2 (26300.1) amd64",
                        "arch": "amd64",
                        "build": "26300.1",
                        "files": {
                          "Core_zh-cn.esd": { "size": "1000", "sha1": "1111111111111111111111111111111111111111", "url": "https://uup.mock/core.esd" },
                          "Pro_zh-cn.esd": { "size": "2000", "sha1": "2222222222222222222222222222222222222222", "url": "https://uup.mock/pro.esd" }
                        }
                      }
                    }
                    """);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        var mctResolver = new MctProductsXmlResolver(mctHandler, scope.Log);
        var isoResolverWaf = new MicrosoftIsoApiResolver(wafIsoHandler, scope.Log);
        var uupResolver = new UupDumpResolver(multiFileUupHandler, "https://uup.mock.local", scope.Log);

        var online = new OnlineImageResolver(mctResolver, isoResolverWaf, uupResolver, scope.Log);

        // 1. Recommended Win11 & Win10 ESDs resolve despite ISO API 403 WAF
        var win11List = await online.FetchRecommendedImagesAsync("Windows 11", "zh-cn");
        var win11Item = Assert.Single(win11List);
        Assert.Equal("mct-win11-25h2-pro-zhcn", win11Item.Id);
        Assert.StartsWith("http://dl.delivery.mp.microsoft.com/filestreamingservice/", win11Item.MirrorUrls[0], StringComparison.OrdinalIgnoreCase);
        Assert.Contains(online.LastDiagnostics, d => d.Contains("WAF", StringComparison.OrdinalIgnoreCase));

        var win10List = await online.FetchRecommendedImagesAsync("Windows 10", "zh-cn");
        var win10Item = Assert.Single(win10List);
        Assert.Equal("mct-win10-22h2-pro-zhcn", win10Item.Id);

        // 2. Load real config\catalog.json and verify empty DirectDownloadUrl items resolve cleanly
        var catalogService = new CatalogService(AppPaths.CatalogFilePath, log: scope.Log, subscriptionService: null, onlineResolver: online);
        var catalog = await catalogService.LoadCatalogAsync();

        CatalogItem cat26h2 = Assert.Single(catalog, i => i.Id == "win11-26h2-x64-zhcn");
        CatalogItem cat25h2 = Assert.Single(catalog, i => i.Id == "win11-25h2-x64-zhcn");
        CatalogItem catWin10 = Assert.Single(catalog, i => i.Id == "win10-22h2-x64-zhcn");

        // 26H2 not in mocked MCT -> honest GA fallback to 25H2 with explicit fallback label
        ResolvedDownloadCandidate? resolved26h2 = await online.ResolveCatalogItemAsync(cat26h2);
        Assert.NotNull(resolved26h2);
        Assert.Equal("25H2", resolved26h2!.Version);
        Assert.Contains("25H2", resolved26h2.Title, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("26H2", resolved26h2.Title, StringComparison.OrdinalIgnoreCase);
        Assert.StartsWith("http://dl.delivery.mp.microsoft.com/filestreamingservice/", resolved26h2.MirrorUrls[0], StringComparison.OrdinalIgnoreCase);

        // 25H2 exact match & CatalogService.ResolveItemOnlineAsync wiring
        CatalogItem filled25h2 = await catalogService.ResolveItemOnlineAsync(cat25h2);
        Assert.False(string.IsNullOrWhiteSpace(filled25h2.DirectDownloadUrl));
        Assert.Equal("25H2", filled25h2.Version);
        Assert.Equal(4712345678L, filled25h2.ExpectedSizeBytes);

        // Win10 22H2 exact match
        ResolvedDownloadCandidate? resolvedWin10 = await online.ResolveCatalogItemAsync(catWin10);
        Assert.NotNull(resolvedWin10);
        Assert.Equal("22H2", resolvedWin10!.Version);
        Assert.Contains("19045", resolvedWin10.MirrorUrls[0], StringComparison.OrdinalIgnoreCase);

        // 3. Multi-file UUP dump separation: IsMultiFileUupSet is true, and FetchRecommendedImagesAsync never masquerades UUP files as single deployable ESD/ISO
        UupPackageResult uupPkg = await online.GetUupPackageAsync("uup-26h2-multi");
        Assert.True(UupDumpResolver.IsMultiFileUupSet(uupPkg));

        var emptyMct = new MctProductsXmlResolver(new StubHttpMessageHandler(_ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)), scope.Log);
        var uupOnlyOnline = new OnlineImageResolver(emptyMct, isoResolverWaf, uupResolver, scope.Log);
        var uupOnlyCandidates = await uupOnlyOnline.FetchRecommendedImagesAsync("Windows 11", "zh-cn");
        Assert.Empty(uupOnlyCandidates);
        Assert.Contains(uupOnlyOnline.LastDiagnostics, d => d.Contains("多文件 UUP", StringComparison.Ordinal));

        // 4. WAF-resilient MicrosoftIsoApiResolver fallback when MCT is unavailable and ISO API succeeds
        var okIsoHandler = new StubHttpMessageHandler(req =>
        {
            string url = req.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("/software-download/windows11", StringComparison.OrdinalIgnoreCase))
            {
                return HtmlResponse("<select id=\"product-edition\"><option value=\"3113\">Windows 11</option></select>");
            }
            if (url.Contains("getskuinformationbyproductedition", StringComparison.OrdinalIgnoreCase))
            {
                return HtmlResponse("<select id=\"product-languages\"><option value='{\"id\":\"19548\",\"language\":\"Chinese (Simplified)\"}'>Chinese</option></select>");
            }
            if (url.Contains("GetProductDownloadLinksBySku", StringComparison.OrdinalIgnoreCase))
            {
                return HtmlResponse("<a href=\"https://software.download.prss.microsoft.com/pr/Win11_25H2_Chinese_Simplified_x64.iso?t=ok\">Win11 ISO</a>");
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        var fallbackOnline = new OnlineImageResolver(emptyMct, new MicrosoftIsoApiResolver(okIsoHandler, scope.Log), uupResolver, scope.Log);
        var isoFallbackList = await fallbackOnline.FetchRecommendedImagesAsync("Windows 11", "zh-cn");
        var isoCand = Assert.Single(isoFallbackList);
        Assert.Equal(DownloadSourceKind.MicrosoftIsoApi, isoCand.SourceKind);
        Assert.Contains("Win11_25H2_Chinese_Simplified_x64.iso", isoCand.MirrorUrls[0], StringComparison.OrdinalIgnoreCase);

        ResolvedDownloadCandidate? catalogIsoFallback = await fallbackOnline.ResolveCatalogItemAsync(cat26h2);
        Assert.NotNull(catalogIsoFallback);
        Assert.Equal(DownloadSourceKind.MicrosoftIsoApi, catalogIsoFallback!.SourceKind);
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
