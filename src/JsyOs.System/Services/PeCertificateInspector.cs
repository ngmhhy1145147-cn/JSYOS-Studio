using System.Formats.Asn1;
using System.Security.Cryptography.X509Certificates;
using JsyOs.Core.Models;

namespace JsyOs.System.Services;

public class PeCertificateInspector
{
    private const ushort ImageDosSignature = 0x5A4D; // MZ
    private const uint ImageNtSignature = 0x00004550; // PE\0\0
    private const ushort Pe32Magic = 0x010B;
    private const ushort Pe32PlusMagic = 0x020B;
    private const ushort WinCertTypePkcsSignedData = 0x0002;
    private const string Pkcs7SignedDataOid = "1.2.840.113549.1.7.2";
    private const string NestedSignatureOid = "1.3.6.1.4.1.311.2.4.1";

    public virtual PeSignatureInfo InspectPeSignature(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return new PeSignatureInfo(string.Empty, false, false, null, null, null, Array.Empty<string>(), EfisSigningGeneration.Unknown, "未提供文件路径。");
        }

        string fullPath;
        try
        {
            fullPath = filePath.StartsWith(@"\\?\", StringComparison.Ordinal) ? filePath : Path.GetFullPath(filePath);
        }
        catch
        {
            fullPath = filePath;
        }

        if (!File.Exists(fullPath))
        {
            return new PeSignatureInfo(fullPath, false, false, null, null, null, Array.Empty<string>(), EfisSigningGeneration.Unknown, $"文件不存在: {fullPath}");
        }

        try
        {
            using var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var br = new BinaryReader(fs);

            if (fs.Length < 64)
            {
                return Unsigned(fullPath, "文件过小，不是有效的 PE 可执行文件。");
            }

            if (br.ReadUInt16() != ImageDosSignature)
            {
                return Unsigned(fullPath, "无效的 DOS MZ 头。");
            }

            fs.Position = 0x3C;
            int eLfanew = br.ReadInt32();
            if (eLfanew <= 0 || eLfanew + 24 > fs.Length)
            {
                return Unsigned(fullPath, "无效的 PE NT 头偏移。");
            }

            fs.Position = eLfanew;
            if (br.ReadUInt32() != ImageNtSignature)
            {
                return Unsigned(fullPath, "无效的 PE\\0\\0 签名。");
            }

            // IMAGE_FILE_HEADER (20 bytes)
            fs.Position = eLfanew + 4 + 16;
            ushort sizeOfOptionalHeader = br.ReadUInt16();

            long optStart = eLfanew + 24L;
            if (optStart + sizeOfOptionalHeader > fs.Length || sizeOfOptionalHeader < 96)
            {
                return Unsigned(fullPath, "PE 可选头长度无效。");
            }

            fs.Position = optStart;
            ushort magic = br.ReadUInt16();
            long numRvaOffset;
            long dataDirOffset;
            if (magic == Pe32Magic)
            {
                numRvaOffset = optStart + 92;
                dataDirOffset = optStart + 96;
            }
            else if (magic == Pe32PlusMagic)
            {
                numRvaOffset = optStart + 108;
                dataDirOffset = optStart + 112;
            }
            else
            {
                return Unsigned(fullPath, $"未知 PE OptionalHeader Magic: 0x{magic:X4}");
            }

            if (dataDirOffset + (5 * 8) > optStart + sizeOfOptionalHeader)
            {
                return Unsigned(fullPath, "PE 不包含 IMAGE_DIRECTORY_ENTRY_SECURITY。");
            }

            fs.Position = numRvaOffset;
            uint numRva = br.ReadUInt32();
            if (numRva <= 4)
            {
                return Unsigned(fullPath, "PE 数据目录项数量不足。");
            }

            fs.Position = dataDirOffset + (4 * 8);
            uint secFileOffset = br.ReadUInt32();
            uint secSize = br.ReadUInt32();

            if (secFileOffset == 0 || secSize < 8 || (long)secFileOffset + secSize > fs.Length)
            {
                return Unsigned(fullPath, "PE 文件未包含 Authenticode 数字签名。");
            }

            var allCerts = new List<X509Certificate2>();
            var signerSerials = new List<string>();
            try
            {
                long tablePos = secFileOffset;
                long tableEnd = (long)secFileOffset + secSize;

                while (tablePos + 8 <= tableEnd)
                {
                    fs.Position = tablePos;
                    uint dwLength = br.ReadUInt32();
                    _ = br.ReadUInt16(); // wRevision
                    ushort wCertType = br.ReadUInt16();

                    if (dwLength < 8 || tablePos + dwLength > tableEnd)
                    {
                        break;
                    }

                    int payloadLen = (int)(dwLength - 8);
                    byte[] payload = br.ReadBytes(payloadLen);

                    if (wCertType == WinCertTypePkcsSignedData && payload.Length > 0)
                    {
                        ExtractPkcs7Certificates(payload, allCerts, signerSerials);
                    }

                    long aligned = ((long)dwLength + 7L) & ~7L;
                    if (aligned <= 0)
                    {
                        break;
                    }
                    tablePos += aligned;
                }

                if (allCerts.Count == 0)
                {
                    return Unsigned(fullPath, "PE 安全目录中未解析到 X.509 签名证书。");
                }

                X509Certificate2 leaf = SelectLeafCertificate(allCerts, signerSerials);
                var chainSubjects = new List<string>();
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                foreach (X509Certificate2 c in allCerts)
                {
                    if (!string.IsNullOrWhiteSpace(c.Subject) && seen.Add(c.Subject))
                    {
                        chainSubjects.Add(c.Subject);
                    }
                    if (!string.IsNullOrWhiteSpace(c.Issuer) && seen.Add(c.Issuer))
                    {
                        chainSubjects.Add(c.Issuer);
                    }
                }

                EfisSigningGeneration gen = ClassifyGeneration(leaf.Subject, leaf.Issuer, chainSubjects);
                string summary = $"已签名 ({gen}): Leaf={leaf.Subject}; Issuer={leaf.Issuer}";
                return new PeSignatureInfo(
                    FilePath: fullPath,
                    FileExists: true,
                    IsSigned: true,
                    Subject: leaf.Subject,
                    Issuer: leaf.Issuer,
                    Thumbprint: leaf.Thumbprint,
                    ChainSubjects: chainSubjects,
                    Generation: gen,
                    Summary: summary);
            }
            finally
            {
                foreach (X509Certificate2 cert in allCerts)
                {
                    cert.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            return new PeSignatureInfo(
                FilePath: fullPath,
                FileExists: true,
                IsSigned: false,
                Subject: null,
                Issuer: null,
                Thumbprint: null,
                ChainSubjects: Array.Empty<string>(),
                Generation: EfisSigningGeneration.Unknown,
                Summary: $"解析 PE 签名失败: {ex.Message}");
        }
    }

    public static EfisSigningGeneration ClassifyGeneration(string? subject, string? issuer, IEnumerable<string>? chainSubjects = null)
    {
        var texts = new List<string>();
        if (!string.IsNullOrWhiteSpace(subject)) texts.Add(subject);
        if (!string.IsNullOrWhiteSpace(issuer)) texts.Add(issuer);
        if (chainSubjects is not null)
        {
            foreach (string s in chainSubjects)
            {
                if (!string.IsNullOrWhiteSpace(s))
                {
                    texts.Add(s);
                }
            }
        }

        if (texts.Count == 0)
        {
            return EfisSigningGeneration.Unknown;
        }

        bool has2026 = false;
        bool has2023 = false;
        bool has2011 = false;

        foreach (string text in texts)
        {
            if (text.Contains("PCA 2026", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("UEFI CA 2026", StringComparison.OrdinalIgnoreCase) ||
                (text.Contains("2026", StringComparison.OrdinalIgnoreCase) &&
                 (text.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("Windows", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("UEFI", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("PCA", StringComparison.OrdinalIgnoreCase))))
            {
                has2026 = true;
            }

            if (text.Contains("Windows UEFI CA 2023", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("UEFI CA 2023", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("PCA 2023", StringComparison.OrdinalIgnoreCase) ||
                (text.Contains("2023", StringComparison.OrdinalIgnoreCase) &&
                 (text.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("Windows", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("UEFI", StringComparison.OrdinalIgnoreCase))))
            {
                has2023 = true;
            }

            if (text.Contains("PCA 2011", StringComparison.OrdinalIgnoreCase) ||
                text.Contains("UEFI CA 2011", StringComparison.OrdinalIgnoreCase) ||
                (text.Contains("2011", StringComparison.OrdinalIgnoreCase) &&
                 (text.Contains("Microsoft", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("Windows", StringComparison.OrdinalIgnoreCase) ||
                  text.Contains("UEFI", StringComparison.OrdinalIgnoreCase))))
            {
                has2011 = true;
            }
        }

        if (has2026) return EfisSigningGeneration.Pca2026OrNewer;
        if (has2023) return EfisSigningGeneration.UefiCa2023;
        if (has2011) return EfisSigningGeneration.Pca2011;
        return EfisSigningGeneration.UnsignedOrCustom;
    }

    private static void ExtractPkcs7Certificates(
        ReadOnlyMemory<byte> pkcsBytes,
        List<X509Certificate2> allCerts,
        List<string> signerSerials,
        int depth = 0)
    {
        if (depth > 4)
        {
            return;
        }

        try
        {
            var root = new AsnReader(pkcsBytes, AsnEncodingRules.BER);
            AsnReader contentInfo = root.ReadSequence();
            string contentType = contentInfo.ReadObjectIdentifier();
            if (!string.Equals(contentType, Pkcs7SignedDataOid, StringComparison.Ordinal))
            {
                return;
            }

            Asn1Tag explicitZeroTag = new(TagClass.ContextSpecific, 0, isConstructed: true);
            if (!contentInfo.HasData || !contentInfo.PeekTag().HasSameClassAndValue(explicitZeroTag))
            {
                return;
            }

            AsnReader contentWrapper = contentInfo.ReadSequence(explicitZeroTag);
            AsnReader signedData = contentWrapper.ReadSequence();

            _ = signedData.ReadInteger(); // version
            _ = signedData.ReadSetOf(); // digestAlgorithms
            _ = signedData.ReadSequence(); // encapContentInfo

            // certificates [0] IMPLICIT CertificateSet OPTIONAL
            if (signedData.HasData && signedData.PeekTag().HasSameClassAndValue(explicitZeroTag))
            {
                AsnReader certsSet = signedData.ReadSetOf(explicitZeroTag);
                while (certsSet.HasData)
                {
                    ReadOnlyMemory<byte> certRaw = certsSet.ReadEncodedValue();
                    try
                    {
                        var cert = new X509Certificate2(certRaw.Span);
                        allCerts.Add(cert);
                    }
                    catch
                    {
                        // Skip non-X.509 extended certificate choices.
                    }
                }
            }

            // crls [1] IMPLICIT OPTIONAL
            Asn1Tag crlsTag = new(TagClass.ContextSpecific, 1, isConstructed: true);
            if (signedData.HasData && signedData.PeekTag().HasSameClassAndValue(crlsTag))
            {
                _ = signedData.ReadEncodedValue();
            }

            // signerInfos SET OF SignerInfo
            if (signedData.HasData && signedData.PeekTag().HasSameClassAndValue(Asn1Tag.SetOf))
            {
                AsnReader signerInfos = signedData.ReadSetOf();
                while (signerInfos.HasData)
                {
                    AsnReader si = signerInfos.ReadSequence();
                    _ = si.ReadInteger(); // version

                    if (si.HasData && si.PeekTag().HasSameClassAndValue(Asn1Tag.Sequence))
                    {
                        AsnReader sid = si.ReadSequence();
                        if (sid.HasData)
                        {
                            _ = sid.ReadEncodedValue(); // issuer Name
                            if (sid.HasData && sid.PeekTag().HasSameClassAndValue(Asn1Tag.Integer))
                            {
                                ReadOnlyMemory<byte> serial = sid.ReadIntegerBytes();
                                string hex = NormalizeSerialHex(Convert.ToHexString(serial.Span));
                                if (!string.IsNullOrEmpty(hex))
                                {
                                    signerSerials.Add(hex);
                                }
                            }
                        }
                    }
                    else if (si.HasData)
                    {
                        _ = si.ReadEncodedValue(); // [0] SubjectKeyIdentifier
                    }

                    // digestAlgorithm, optional signedAttrs [0], signatureAlgorithm, signature, optional unsignedAttrs [1]
                    if (si.HasData) _ = si.ReadEncodedValue(); // digestAlgorithm
                    Asn1Tag signedAttrsTag = new(TagClass.ContextSpecific, 0, isConstructed: true);
                    if (si.HasData && si.PeekTag().HasSameClassAndValue(signedAttrsTag))
                    {
                        _ = si.ReadEncodedValue();
                    }
                    if (si.HasData) _ = si.ReadEncodedValue(); // signatureAlgorithm
                    if (si.HasData) _ = si.ReadEncodedValue(); // signature

                    Asn1Tag unsignedAttrsTag = new(TagClass.ContextSpecific, 1, isConstructed: true);
                    if (si.HasData && si.PeekTag().HasSameClassAndValue(unsignedAttrsTag))
                    {
                        AsnReader attrs = si.ReadSetOf(unsignedAttrsTag);
                        while (attrs.HasData)
                        {
                            AsnReader attr = attrs.ReadSequence();
                            string attrOid = attr.ReadObjectIdentifier();
                            if (string.Equals(attrOid, NestedSignatureOid, StringComparison.Ordinal) &&
                                attr.HasData && attr.PeekTag().HasSameClassAndValue(Asn1Tag.SetOf))
                            {
                                AsnReader values = attr.ReadSetOf();
                                while (values.HasData)
                                {
                                    ReadOnlyMemory<byte> nestedPkcs = values.ReadEncodedValue();
                                    ExtractPkcs7Certificates(nestedPkcs, allCerts, signerSerials, depth + 1);
                                }
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Ignore malformed ASN.1 sections; return any certificates extracted so far.
        }
    }

    private static X509Certificate2 SelectLeafCertificate(List<X509Certificate2> certs, List<string> signerSerials)
    {
        if (signerSerials.Count > 0)
        {
            foreach (string serial in signerSerials)
            {
                X509Certificate2? match = certs.FirstOrDefault(
                    c => string.Equals(NormalizeSerialHex(c.SerialNumber), serial, StringComparison.OrdinalIgnoreCase));
                if (match is not null)
                {
                    return match;
                }
            }
        }

        X509Certificate2? nonCa = certs.FirstOrDefault(c =>
        {
            foreach (X509Extension ext in c.Extensions)
            {
                if (ext is X509BasicConstraintsExtension bc && bc.CertificateAuthority)
                {
                    return false;
                }
            }
            return !string.Equals(c.Subject, c.Issuer, StringComparison.OrdinalIgnoreCase);
        });

        return nonCa ?? certs[0];
    }

    private static string NormalizeSerialHex(string hex)
    {
        string trimmed = (hex ?? string.Empty).Trim().TrimStart('0');
        return string.IsNullOrEmpty(trimmed) ? "0" : trimmed.ToUpperInvariant();
    }

    private static PeSignatureInfo Unsigned(string fullPath, string summary) =>
        new(fullPath, true, false, null, null, null, Array.Empty<string>(), EfisSigningGeneration.UnsignedOrCustom, summary);
}
