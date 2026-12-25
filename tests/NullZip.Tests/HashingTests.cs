using System.Buffers.Binary;
using System.Text;
using NullZip.Core.Hashing;

namespace NullZip.Tests;

public class HashingTests
{
    private static byte[] Ascii(string text) => Encoding.ASCII.GetBytes(text);

    private static byte[] Sequential(int length, int modulo = 256)
    {
        var data = new byte[length];
        for (var i = 0; i < length; i++)
        {
            data[i] = (byte)(i % modulo);
        }
        return data;
    }

    private static byte[] HexBytes(string hex) => Convert.FromHexString(hex);

    // ---------------------------------------------------------------- CRC-64

    [Fact]
    public void Crc64_MatchesEcma182CheckValue()
    {
        Assert.Equal(0UL, Crc64.Compute([]));
        Assert.Equal(0x6C40DF5F0B497347UL, Crc64.Compute(Ascii("123456789")));
        Assert.Equal(0x66501A349A0E0855UL, Crc64.Compute(Ascii("abc")));
    }

    [Fact]
    public void Crc64_ChunkedAppendMatchesOneShot()
    {
        var data = Sequential(5000);
        var expected = Crc64.Compute(data);
        foreach (var chunk in new[] { 1, 7, 64, 113, 1000 })
        {
            var crc = new Crc64();
            for (var offset = 0; offset < data.Length; offset += chunk)
            {
                crc.Append(data.AsSpan(offset, Math.Min(chunk, data.Length - offset)));
            }
            Assert.Equal(expected, crc.Value);
        }
    }

    // ---------------------------------------------------------------- XXH64

    public static TheoryData<int, string> XxHash64Vectors => new()
    {
        { 0, "ef46db3751d8e999" },
        { 1, "e934a84adb052768" },
        { 4, "ffced8604453cc1e" },
        { 31, "c346d2b59b4d8ee1" },
        { 32, "cbf59c5116ff32b4" },
        { 33, "0c535d1acafb8ead" },
        { 64, "f7c67301db6713f0" },
        { 100, "6ac1e58032166597" },
        { 512, "7b3bfcaac0348ac0" },
        { 2048, "68534a48b7bf5f4d" }
    };

    [Theory]
    [MemberData(nameof(XxHash64Vectors))]
    public void XxHash64_MatchesReferenceImplementation(int length, string expectedHex)
    {
        // Input byte i is (byte)i for both the reference C harness and Sequential().
        var data = Sequential(length);
        var expected = Convert.ToUInt64(expectedHex, 16);
        Assert.Equal(expected, XxHash64.Compute(data));
        Assert.Equal(expectedHex, XxHash64.Compute(data).ToString("x16"));
    }

    [Fact]
    public void XxHash64_MatchesPublishedStrings()
    {
        Assert.Equal(0xEF46DB3751D8E999UL, XxHash64.Compute([]));
        Assert.Equal(0xD24EC4F1A98C6E5BUL, XxHash64.Compute(Ascii("a")));
        Assert.Equal(0x44BC2CF5AD770999UL, XxHash64.Compute(Ascii("abc")));
        Assert.Equal(0x8CB841DB40E6AE83UL, XxHash64.Compute(Ascii("123456789")));
    }

    [Fact]
    public void XxHash64_SupportsSeeds()
    {
        // Reference: XXH64("abc", 3, 0x9E3779B185EBCA87) == 0xa7cb2aac405e36c7
        Assert.Equal(0xA7CB2AAC405E36C7UL, XxHash64.Compute(Ascii("abc"), 0x9E3779B185EBCA87UL));
    }

    [Fact]
    public void XxHash64_ChunkedAndRepeatedGetHashMatchOneShot()
    {
        var data = Sequential(4099);
        var expected = XxHash64.Compute(data);
        foreach (var chunk in new[] { 1, 2, 3, 7, 8, 9, 31, 32, 33, 100, 512 })
        {
            var hasher = new XxHash64();
            for (var offset = 0; offset < data.Length; offset += chunk)
            {
                hasher.Append(data.AsSpan(offset, Math.Min(chunk, data.Length - offset)));
                _ = hasher.GetHash(); // must not mutate state
            }
            Assert.Equal(expected, hasher.GetHash());
            Assert.Equal(expected, hasher.GetHash());
        }
    }

    // ---------------------------------------------------------------- BLAKE2sp

    public static TheoryData<int, string> Blake2spUnkeyedVectors => new()
    {
        { 0, "dd0e891776933f43c7d032b08a917e25741f8aa9a12c12e1cac8801500f2ca4f" },
        { 1, "a6b9eecc25227ad788c99d3f236debc8da408849e9a5178978727a81457f7239" },
        { 2, "dacadece7a8e6bf3abfe324ca695436984b8195d29f6bbd896e41e18e21c9145" },
        { 3, "ed14413b40da689f1f7fed2b08dff45b8092db5ec2c3610e02724d202f423c46" },
        { 31, "afe1a0591c491d416eb64f6286f3ba29d4c9998214a3831c39014ac030557945" },
        { 32, "67ff6acdbe8a99a166a5d9cf32136506b548d6c947c24c699cea3afd92adfaca" },
        { 33, "bfb4d0c7112075262c2dd248f334b2ef1540087ecc7382bc2a272575c5009f70" },
        { 63, "1024c940be7341449b5010522b509f65bbdc1287b455c2bb7f72b2c92fd0d189" },
        { 64, "52603b6cbfad4966cb044cb267568385cf35f21e6c45cf30aed19832cb51e9f5" },
        { 65, "fff24d3cc729d395daf978b0157306cb495797e6c8dca1731d2f6f81b849baae" },
        { 127, "a626543c271fccc3e4450b48d66bc9cbdeb25e5d077a6213cd90cbbd0fd22076" },
        { 128, "05cf3a90049116dc60efc31536aaa3d167762994892876dcb7ef3fbecd7449c0" },
        { 129, "ccd61c926cc1e5e9128c021c0c6e92aefc4ffbde394dd6f3b7d87a8ced896014" },
        { 255, "25059f10605e67adfe681350666e15ae976a5a571c13cf5bc8053f430e120a52" },
        { 256, "5140cfbe0c4ec095dd01713dc470e0ca049e5ba8671984cd28ab510dffee97cd" },
        { 511, "50285271956932d39b0967202b56006cbb6d738ee29e5a867edf72c8c4386f1b" },
        { 512, "322ce06cc141a0b3d89bcdcfcb385975dbca56e5719a78c34000fcec2e15b55d" },
        { 513, "1336628c7f1541c7815fc0ff1fb5dfb07a85cf5a17a2872a3ce4b322d4a03d0b" },
        { 1023, "13bc5720de247edd4dc087a08a1e44388bf2047b102c5d878a86c8aa10e50019" },
        { 1024, "c9f79171d19c3703b7ebf9f762ce3fd24b302e2281f72da31a65014ff923c859" },
        { 1025, "1cf65560deef7dad5282fa8b42e289d71a43b972b24eb3c8ed4d6e725e5f14ad" },
        { 2048, "2f2446d594620c85b60de83a27275f6145fc45cbfc2f4483a8592fdcc66111c3" }
    };

    [Theory]
    [MemberData(nameof(Blake2spUnkeyedVectors))]
    public void Blake2sp_UnkeyedMatchesReferenceImplementation(int length, string expectedHex)
    {
        var digest = Blake2sp.Compute(Sequential(length));
        Assert.Equal(expectedHex, Convert.ToHexString(digest).ToLowerInvariant());
    }

    [Fact]
    public void Blake2sp_MatchesAbcVector()
    {
        Assert.Equal(
            "70f75b58f1fecab821db43c88ad84edde5a52600616cd22517b7bb14d440a7d5",
            Convert.ToHexString(Blake2sp.Compute(Ascii("abc"))).ToLowerInvariant());
    }

    public static TheoryData<int, string> Blake2spKeyedVectors => new()
    {
        { 0, "715cb13895aeb678f6124160bff21465b30f4f6874193fc851b4621043f09cc6" },
        { 1, "40578ffa52bf51ae1866f4284d3a157fc1bcd36ac13cbdcb0377e4d0cd0b6603" },
        { 2, "67e3097545bad7e852d74d4eb548eca7c219c202a7d088db0efeac0eac304249" },
        { 32, "8aaa8d805c58881ff379fbd42c6bf6f14c6c73df8071b3b228981109ccc015f9" },
        { 33, "91fdd262203916394740952bce72b64babb6f721344dee8250bf0e46f1ba188f" },
        { 63, "e85594700e3922a1e8e41eb8b064e7ac6d949d13b5a34523e5a6beac03c8ab29" },
        { 64, "1d3701a5661bd31ab20562bd07b74dd19ac8f3524b73ce7bc996b788afd2f317" },
        { 65, "874e1938033d7d383597a2a65f58b554e41106f6d1d50e9ba0eb685f6b6da071" },
        { 255, "0c8a36597d7461c63a94732821c941856c668376606c86a52de0ee4104c615db" }
    };

    [Theory]
    [MemberData(nameof(Blake2spKeyedVectors))]
    public void Blake2sp_KeyedMatchesOfficialKnownAnswerTests(int length, string expectedHex)
    {
        // Official blake2sp-kat.txt: key = 00 01 ... 1f, input byte i = (byte)i.
        var key = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();
        var input = Sequential(length);
        var hasher = new Blake2sp(key);
        hasher.Append(input);
        var digest = hasher.Finish();
        Assert.Equal(expectedHex, Convert.ToHexString(digest).ToLowerInvariant());
    }

    [Fact]
    public void Blake2sp_ChunkedAppendMatchesOneShot()
    {
        foreach (var length in new[] { 0, 1, 63, 64, 65, 511, 512, 513, 1024, 3000 })
        {
            var data = Sequential(length, 251);
            var expected = Blake2sp.Compute(data);
            foreach (var chunk in new[] { 1, 7, 64, 100, 511, 512, 1000 })
            {
                var hasher = new Blake2sp();
                for (var offset = 0; offset < data.Length; offset += chunk)
                {
                    hasher.Append(data.AsSpan(offset, Math.Min(chunk, data.Length - offset)));
                }
                Assert.Equal(expected, hasher.Finish());
            }
        }
    }

    [Fact]
    public void Blake2sp_RejectsOversizedKeys()
    {
        Assert.Throws<ArgumentException>(() => new Blake2sp(new byte[33]));
    }

    // ---------------------------------------------------------------- BLAKE3

    public static TheoryData<int, string> Blake3OfficialVectors => new()
    {
        { 0, "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262" },
        { 1, "2d3adedff11b61f14c886e35afa036736dcd87a74d27b5c1510225d0f592e213" },
        { 2, "7b7015bb92cf0b318037702a6cdd81dee41224f734684c2c122cd6359cb1ee63" },
        { 3, "e1be4d7a8ab5560aa4199eea339849ba8e293d55ca0a81006726d184519e647f" },
        { 4, "f30f5ab28fe047904037f77b6da4fea1e27241c5d132638d8bedce9d40494f32" },
        { 5, "b40b44dfd97e7a84a996a91af8b85188c66c126940ba7aad2e7ae6b385402aa2" },
        { 6, "06c4e8ffb6872fad96f9aaca5eee1553eb62aed0ad7198cef42e87f6a616c844" },
        { 7, "3f8770f387faad08faa9d8414e9f449ac68e6ff0417f673f602a646a891419fe" },
        { 8, "2351207d04fc16ade43ccab08600939c7c1fa70a5c0aaca76063d04c3228eaeb" },
        { 63, "e9bc37a594daad83be9470df7f7b3798297c3d834ce80ba85d6e207627b7db7b" },
        { 64, "4eed7141ea4a5cd4b788606bd23f46e212af9cacebacdc7d1f4c6dc7f2511b98" },
        { 65, "de1e5fa0be70df6d2be8fffd0e99ceaa8eb6e8c93a63f2d8d1c30ecb6b263dee" },
        { 127, "d81293fda863f008c09e92fc382a81f5a0b4a1251cba1634016a0f86a6bd640d" },
        { 128, "f17e570564b26578c33bb7f44643f539624b05df1a76c81f30acd548c44b45ef" },
        { 129, "683aaae9f3c5ba37eaaf072aed0f9e30bac0865137bae68b1fde4ca2aebdcb12" },
        { 1023, "10108970eeda3eb932baac1428c7a2163b0e924c9a9e25b35bba72b28f70bd11" },
        { 1024, "42214739f095a406f3fc83deb889744ac00df831c10daa55189b5d121c855af7" },
        { 1025, "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444" },
        { 2048, "e776b6028c7cd22a4d0ba182a8bf62205d2ef576467e838ed6f2529b85fba24a" },
        { 2049, "5f4d72f40d7a5f82b15ca2b2e44b1de3c2ef86c426c95c1af0b6879522563030" },
        { 3072, "b98cb0ff3623be03326b373de6b9095218513e64f1ee2edd2525c7ad1e5cffd2" },
        { 3073, "7124b49501012f81cc7f11ca069ec9226cecb8a2c850cfe644e327d22d3e1cd3" },
        { 4096, "015094013f57a5277b59d8475c0501042c0b642e531b0a1c8f58d2163229e969" },
        { 4097, "9b4052b38f1c5fc8b1f9ff7ac7b27cd242487b3d890d15c96a1c25b8aa0fb995" },
        { 5120, "9cadc15fed8b5d854562b26a9536d9707cadeda9b143978f319ab34230535833" },
        { 5121, "628bd2cb2004694adaab7bbd778a25df25c47b9d4155a55f8fbd79f2fe154cff" },
        { 6144, "3e2e5b74e048f3add6d21faab3f83aa44d3b2278afb83b80b3c35164ebeca205" },
        { 6145, "f1323a8631446cc50536a9f705ee5cb619424d46887f3c376c695b70e0f0507f" },
        { 7168, "61da957ec2499a95d6b8023e2b0e604ec7f6b50e80a9678b89d2628e99ada77a" },
        { 7169, "a003fc7a51754a9b3c7fae0367ab3d782dccf28855a03d435f8cfe74605e7817" },
        { 8192, "aae792484c8efe4f19e2ca7d371d8c467ffb10748d8a5a1ae579948f718a2a63" },
        { 8193, "bab6c09cb8ce8cf459261398d2e7aef35700bf488116ceb94a36d0f5f1b7bc3b" },
        { 16384, "f875d6646de28985646f34ee13be9a576fd515f76b5b0a26bb324735041ddde4" },
        { 31744, "62b6960e1a44bcc1eb1a611a8d6235b6b4b78f32e7abc4fb4c6cdcce94895c47" },
        { 102400, "bc3e3d41a1146b069abffad3c0d44860cf664390afce4d9661f7902e7943e085" }
    };

    [Theory]
    [MemberData(nameof(Blake3OfficialVectors))]
    public void Blake3_MatchesOfficialTestVectors(int length, string expectedHex)
    {
        // Official BLAKE3 test input: repeating 0, 1, 2, ..., 250.
        var data = Sequential(length, 251);
        Assert.Equal(expectedHex, Convert.ToHexString(Blake3.Compute(data)).ToLowerInvariant());
    }

    public static TheoryData<int, string> Blake3KeyedVectors => new()
    {
        { 0, "92b2b75604ed3c761f9d6f62392c8a9227ad0ea3f09573e783f1498a4ed60d26" },
        { 1, "6d7878dfff2f485635d39013278ae14f1454b8c0a3a2d34bc1ab38228a80c95b" },
        { 64, "ba8ced36f327700d213f120b1a207a3b8c04330528586f414d09f2f7d9ccb7e6" },
        { 65, "c0a4edefa2d2accb9277c371ac12fcdbb52988a86edc54f0716e1591b4326e72" },
        { 1024, "75c46f6f3d9eb4f55ecaaee480db732e6c2105546f1e675003687c31719c7ba4" },
        { 1025, "357dc55de0c7e382c900fd6e320acc04146be01db6a8ce7210b7189bd664ea69" },
        { 102400, "1c35d1a5811083fd7119f5d5d1ba027b4d01c0c6c49fb6ff2cf75393ea5db4a7" }
    };

    [Theory]
    [MemberData(nameof(Blake3KeyedVectors))]
    public void Blake3_KeyedHashMatchesOfficialTestVectors(int length, string expectedHex)
    {
        var hasher = new Blake3(Ascii("whats the Elvish word for friend"));
        hasher.Append(Sequential(length, 251));
        Assert.Equal(expectedHex, Convert.ToHexString(hasher.Finish()).ToLowerInvariant());
    }

    public static TheoryData<int, string> Blake3DeriveKeyVectors => new()
    {
        { 0, "2cc39783c223154fea8dfb7c1b1660f2ac2dcbd1c1de8277b0b0dd39b7e50d7d" },
        { 1, "b3e2e340a117a499c6cf2398a19ee0d29cca2bb7404c73063382693bf66cb06c" },
        { 64, "a5c4a7053fa86b64746d4bb688d06ad1f02a18fce9afd3e818fefaa7126bf73e" },
        { 65, "51fd05c3c1cfbc8ed67d139ad76f5cf8236cd2acd26627a30c104dfd9d3ff8a8" },
        { 1024, "7356cd7720d5b66b6d0697eb3177d9f8d73a4a5c5e968896eb6a689684302706" },
        { 1025, "effaa245f065fbf82ac186839a249707c3bddf6d3fdda22d1b95a3c970379bcb" },
        { 102400, "4652cff7a3f385a6103b5c260fc1593e13c778dbe608efb092fe7ee69df6e9c6" }
    };

    [Theory]
    [MemberData(nameof(Blake3DeriveKeyVectors))]
    public void Blake3_DeriveKeyMatchesOfficialTestVectors(int length, string expectedHex)
    {
        var hasher = Blake3.CreateDeriveKeyHasher("BLAKE3 2019-12-27 16:29:52 test vectors context");
        hasher.Append(Sequential(length, 251));
        Assert.Equal(expectedHex, Convert.ToHexString(hasher.Finish()).ToLowerInvariant());
    }

    [Fact]
    public void Blake3_ExtendedOutputMatchesOfficialTestVectors()
    {
        const string emptyExtended =
            "af1349b9f5f9a1a6a0404dea36dcc9499bcb25c9adc112b7cc9a93cae41f3262" +
            "e00f03e7b69af26b7faaf09fcd333050338ddfe085b8cc869ca98b206c08243a" +
            "26f5487789e8f660afe6c99ef9e0c52b92e7393024a80459cf91f476f9ffdbda" +
            "7001c22e159b402631f277ca96f2defdf1078282314e763699a31c5363165421cce14d";
        const string length1025Extended =
            "d00278ae47eb27b34faecf67b4fe263f82d5412916c1ffd97c8cb7fb814b8444" +
            "f4c4a22b4b399155358a994e52bf255de60035742ec71bd08ac275a1b51cc6bf" +
            "e332b0ef84b409108cda080e6269ed4b3e2c3f7d722aa4cdc98d16deb554e562" +
            "7be8f955c98e1d5f9565a9194cad0c4285f93700062d9595adb992ae68ff12800ab67a";

        var emptyOutput = new byte[131];
        new Blake3().Finish(emptyOutput);
        Assert.Equal(emptyExtended, Convert.ToHexString(emptyOutput).ToLowerInvariant());

        var hasher = new Blake3();
        hasher.Append(Sequential(1025, 251));
        var output = new byte[131];
        hasher.Finish(output);
        Assert.Equal(length1025Extended, Convert.ToHexString(output).ToLowerInvariant());
    }

    [Fact]
    public void Blake3_ChunkedAppendMatchesOneShot()
    {
        foreach (var length in new[] { 0, 1, 63, 64, 65, 1023, 1024, 1025, 2048, 2049, 3072, 4096, 5120, 8192, 31744 })
        {
            var data = Sequential(length, 251);
            var expected = Blake3.Compute(data);
            foreach (var chunk in new[] { 1, 7, 64, 100, 1024, 1337 })
            {
                var hasher = new Blake3();
                for (var offset = 0; offset < data.Length; offset += chunk)
                {
                    hasher.Append(data.AsSpan(offset, Math.Min(chunk, data.Length - offset)));
                }
                Assert.Equal(expected, hasher.Finish());
            }
        }
    }

    [Fact]
    public void Blake3_RejectsWrongKeyLength()
    {
        Assert.Throws<ArgumentException>(() => new Blake3(new byte[31]));
        Assert.Throws<ArgumentException>(() => new Blake3(new byte[33]));
    }

    // ---------------------------------------------------------------- Catalog and multi-hashing

    [Fact]
    public void ChecksumService_ComputesEveryCatalogAlgorithmForAbc()
    {
        var expected = new Dictionary<ChecksumAlgorithm, string>
        {
            [ChecksumAlgorithm.Crc32] = "352441c2",
            [ChecksumAlgorithm.Crc64] = "66501a349a0e0855",
            [ChecksumAlgorithm.XxHash64] = "44bc2cf5ad770999",
            [ChecksumAlgorithm.Blake3] = "6437b3ac38465133ffb63b75273a8db548c558465d79db03fd359c6cd5bd9d85",
            [ChecksumAlgorithm.Blake2sp] = "70f75b58f1fecab821db43c88ad84edde5a52600616cd22517b7bb14d440a7d5",
            [ChecksumAlgorithm.Sha256] = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad",
            [ChecksumAlgorithm.Sha512] = "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f",
            [ChecksumAlgorithm.Sha384] = "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7",
            [ChecksumAlgorithm.Sha1] = "a9993e364706816aba3e25717850c26c9cd0d89d"
        };

        var digests = ChecksumService.Compute(Ascii("abc"), ChecksumCatalog.All.Select(d => d.Algorithm));
        Assert.Equal(ChecksumCatalog.All.Count, digests.Count);
        for (var i = 0; i < digests.Count; i++)
        {
            var digest = digests[i];
            Assert.Equal(ChecksumCatalog.All[i].Algorithm, digest.Algorithm);
            Assert.Equal(expected[digest.Algorithm], digest.Hex);
            Assert.Equal(ChecksumCatalog.All[i].DigestBytes, digest.Bytes.Length);
            Assert.Equal(ChecksumCatalog.All[i].DigestBytes * 2, digest.Hex.Length);
        }
    }

    [Fact]
    public void MultiHasher_DeduplicatesAndKeepsCatalogOrder()
    {
        var selection = new[]
        {
            ChecksumAlgorithm.Sha1, ChecksumAlgorithm.Blake3, ChecksumAlgorithm.Sha1, ChecksumAlgorithm.Crc32
        };
        var digests = ChecksumService.Compute(Ascii("abc"), selection);
        Assert.Equal(
            new[] { ChecksumAlgorithm.Crc32, ChecksumAlgorithm.Blake3, ChecksumAlgorithm.Sha1 },
            digests.Select(d => d.Algorithm).ToArray());
    }

    [Fact]
    public void MultiHasher_RejectsEmptySelection()
    {
        Assert.Throws<ArgumentException>(() => new MultiHasher([]));
    }

    [Fact]
    public async Task ChecksumService_FileStreamingMatchesInMemoryAndReportsProgress()
    {
        // Larger than the 1 MB streaming buffer so multiple progress reports are produced.
        var data = Sequential(2_350_123, 251);
        var path = Path.Combine(Path.GetTempPath(), $"nullzip-hash-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, data);
        try
        {
            var algorithms = ChecksumCatalog.All.Select(d => d.Algorithm).ToList();
            var inMemory = ChecksumService.Compute(data, algorithms);

            long lastReported = 0;
            var reports = 0;
            var progress = new SynchronousProgress<long>(value =>
            {
                Assert.True(value >= lastReported);
                lastReported = value;
                reports++;
            });

            var streamed = await ChecksumService.ComputeFileAsync(path, algorithms, progress);
            Assert.Equal(data.Length, lastReported);
            Assert.True(reports >= 2);
            Assert.Equal(inMemory.Count, streamed.Count);
            for (var i = 0; i < inMemory.Count; i++)
            {
                Assert.Equal(inMemory[i].Algorithm, streamed[i].Algorithm);
                Assert.Equal(inMemory[i].Hex, streamed[i].Hex);
            }
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ChecksumService_FileStreamingSupportsCancellation()
    {
        var data = new byte[128 * 1024];
        var path = Path.Combine(Path.GetTempPath(), $"nullzip-hash-{Guid.NewGuid():N}.bin");
        await File.WriteAllBytesAsync(path, data);
        try
        {
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(
                () => ChecksumService.ComputeFileAsync(path, [ChecksumAlgorithm.Sha256], cancellationToken: cts.Token));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ChecksumMatcher_HandlesCommonCopiedFormats()
    {
        var digest = ChecksumService.Compute(Ascii("abc"), [ChecksumAlgorithm.Sha256])[0];
        Assert.True(ChecksumMatcher.Matches("BA7816BF8F01CFEA414140DE5DAE2223B00361A396177A9CB410FF61F20015AD", digest));
        Assert.True(ChecksumMatcher.Matches("ba:78:16:bf:8f:01:cf:ea:41:41:40:de:5d:ae:22:23:b0:03:61:a3:96:17:7a:9c:b4:10:ff:61:f2:00:15:ad", digest));
        Assert.True(ChecksumMatcher.Matches("  ba7816bf 8f01cfea-414140de 5dae2223 b00361a3 96177a9c b410ff61 f20015ad  ", digest));
        Assert.False(ChecksumMatcher.Matches("", digest));
        Assert.False(ChecksumMatcher.Matches("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ae", digest));
        Assert.True(ChecksumMatcher.IsWellFormed("AA:BB:CC"));
        Assert.False(ChecksumMatcher.IsWellFormed("not hex"));
        Assert.False(ChecksumMatcher.IsWellFormed("   "));
    }

    [Fact]
    public void ChecksumCatalog_IdsAreUniqueAndParseable()
    {
        Assert.Equal(ChecksumCatalog.All.Count, ChecksumCatalog.All.Select(d => d.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        foreach (var definition in ChecksumCatalog.All)
        {
            Assert.Same(definition, ChecksumCatalog.Find(definition.Id));
            Assert.Same(definition, ChecksumCatalog.Get(definition.Algorithm));
        }
        Assert.Null(ChecksumCatalog.Find("md5"));
    }

    [Fact]
    public void ChecksumDigest_ExposesBigEndianBytes()
    {
        var crc64 = new ChecksumDigest(ChecksumAlgorithm.Crc64, new byte[8]);
        Assert.Equal(new byte[8], crc64.Bytes);
        var digest = ChecksumService.Compute(Ascii("123456789"), [ChecksumAlgorithm.Crc64, ChecksumAlgorithm.XxHash64]);
        Assert.Equal("6c40df5f0b497347", digest[0].Hex);
        Assert.Equal("8cb841db40e6ae83", digest[1].Hex);
        Assert.Equal(0x6C40DF5F0B497347UL, BinaryPrimitives.ReadUInt64BigEndian(digest[0].Bytes));
    }

    private sealed class SynchronousProgress<T> : IProgress<T>
    {
        private readonly Action<T> _handler;

        public SynchronousProgress(Action<T> handler) => _handler = handler;

        public void Report(T value) => _handler(value);
    }
}
