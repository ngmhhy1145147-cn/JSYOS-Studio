using JsyOs.System.Services;
using Xunit;

namespace JsyOs.Tests.Unit;

public sealed class ParsersUnitTests
{
    [Fact]
    public void ParseBcdEnumOutput_ParsesChineseDescriptionsAndDeviceOptions()
    {
        const string sample = """
            Windows 启动管理器
            --------------------
            identifier              {bootmgr}
            device                  partition=\Device\HarddiskVolume7
            path                    \EFI\Microsoft\Boot\bootmgfw.efi
            description             Windows Boot Manager
            default                 {current}
            displayorder            {current}
                                    {88888866-7880-46de-8439-4fc3d0fb4ce6}
            timeout                 30

            Windows 启动加载器
            -------------------
            identifier              {current}
            device                  partition=C:
            path                    \Windows\system32\winload.efi
            description             Windows 11 (C盘旧系统)
            osdevice                partition=C:

            Windows 启动加载器
            -------------------
            identifier              {88888866-7880-46de-8439-4fc3d0fb4ce6}
            device                  ramdisk=[C:]\WEPE\WEPE64.WIM,{888885bd-e62a-4d9f-b133-f2551f11e866}
            path                    \windows\system32\boot\winload.efi
            description             微 PE 工具箱
            osdevice                ramdisk=[C:]\WEPE\WEPE64.WIM,{888885bd-e62a-4d9f-b133-f2551f11e866}
            winpe                   Yes

            设备选项
            --------
            identifier              {888885bd-e62a-4d9f-b133-f2551f11e866}
            ramdisksdidevice        partition=C:
            ramdisksdipath          \WEPE\WEPE.SDI
            """;

        var snapshot = BcdService.ParseBcdEnumOutput(sample, null);
        Assert.Equal("{current}", snapshot.BootManagerDefault);
        Assert.Equal(30, snapshot.BootManagerTimeout);
        Assert.Equal(2, snapshot.DisplayOrder.Count);

        var wepe = snapshot.Entries.Single(e => e.Identifier == "{88888866-7880-46de-8439-4fc3d0fb4ce6}");
        Assert.Equal("微 PE 工具箱", wepe.Description);
        Assert.True(wepe.IsWinPe);
        Assert.Equal("partition=C:", wepe.SdiDevice);
        Assert.Equal(@"\WEPE\WEPE.SDI", wepe.SdiPath);
    }

    [Fact]
    public void ParseDismGetImageInfo_And_ParseWimXml_ExtractMetadata()
    {
        const string dismSample = """
            Deployment Image Servicing and Management tool
            Version: 10.0.26100.1

            Details for image : C:\WEPE\WEPE64.WIM

            Index : 1
            Name : Microsoft Windows PE (amd64)
            Description : WEPE x64
            Size : 1,234,567,890 bytes
            Architecture : x64
            Edition ID : WindowsPE
            Created : 2024/01/01 - 12:00:00
            """;

        var dismImages = ImageDeployService.ParseDismGetImageInfo(dismSample);
        Assert.Single(dismImages);
        Assert.Equal(1, dismImages[0].Index);
        Assert.Equal("Microsoft Windows PE (amd64)", dismImages[0].Name);
        Assert.Equal(1234567890L, dismImages[0].TotalBytes);
        Assert.Equal("x64", dismImages[0].Architecture);

        const string wimXml = """
            <WIM>
              <IMAGE INDEX="1">
                <NAME>Windows 11 Enterprise</NAME>
                <DISPLAYNAME>Windows 11 企业版</DISPLAYNAME>
                <TOTALBYTES>18454937600</TOTALBYTES>
                <WINDOWS>
                  <ARCH>9</ARCH>
                  <EDITIONID>Enterprise</EDITIONID>
                </WINDOWS>
              </IMAGE>
            </WIM>
            """;

        var xmlImages = ImageDeployService.ParseWimXml(wimXml);
        Assert.Single(xmlImages);
        Assert.Equal("Windows 11 Enterprise", xmlImages[0].Name);
        Assert.Equal("Windows 11 企业版", xmlImages[0].DisplayName);
        Assert.Equal("Enterprise", xmlImages[0].Edition);
        Assert.Equal("x64", xmlImages[0].Architecture);
        Assert.Equal(18454937600L, xmlImages[0].TotalBytes);
    }
}
