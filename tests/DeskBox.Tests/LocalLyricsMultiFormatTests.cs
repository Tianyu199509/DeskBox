using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using DeskBox.Contracts;
using DeskBox.Services.Lyrics;

namespace DeskBox.Tests;

public sealed class LocalLyricsMultiFormatTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(
        Path.GetTempPath(),
        "DeskBox_LocalLyricsMultiFormatTests_" + Guid.NewGuid().ToString("N"));

    public LocalLyricsMultiFormatTests()
    {
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
        }
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_DecryptsQqMusicQmcQrc_MergesCompanionQmtsAndIgnoresQmRoma()
    {
        string qmDir = Path.Combine(_tempRoot, "QQMusicLyricNew");
        Directory.CreateDirectory(qmDir);

        const string qrcXml =
            "<?xml version=\"1.0\" encoding=\"utf-8\"?>\n" +
            "<QrcInfos>\n" +
            "<QrcHeadInfo SaveTime=\"0\" Version=\"100\"/>\n" +
            "<LyricInfo LyricCount=\"1\">\n" +
            "<Lyric_1 LyricType=\"1\" LyricContent=\"[ti:我不难过]\n" +
            "[ar:孙燕姿]\n" +
            "[al:未完成]\n" +
            "[offset:0]\n" +
            "[0,0]我不难过(0,0) - (0,0)孙燕姿(0,0)\n" +
            "[0,0]词：杨明学(0,0)\n" +
            "[31290,5808]又(31290,248)站(31538,353)在(31891,260)你(32151,297)家(32448,303)的(32751,389)门(33140,865)口(34005,993)\n" +
            "[38120,4200]我(38120,300)们(38420,350)重(38770,400)复(39170,450)沉(39620,500)默(40120,600)\"/>\n" +
            "</LyricInfo>\n" +
            "</QrcInfos>";

        const string qmtsLrc = """
            [ti:我不难过]
            [00:00.00]//
            [00:31.29]Standing at your doorway once again
            [00:38.10]We repeat our silence
            """;

        const string qmRomaQrc = """
            [0,1500]wo bu nan guo
            [31290,5808]you zhan zai ni jia de men kou
            """;

        byte[] encryptedPrimary = EncryptLocalQmcQrcBytesForTesting(Encoding.UTF8.GetBytes(qrcXml));
        byte[] encryptedTrans = EncryptLocalQmcQrcBytesForTesting(Encoding.UTF8.GetBytes(qmtsLrc));
        byte[] encryptedRoma = EncryptLocalQmcQrcBytesForTesting(Encoding.UTF8.GetBytes(qmRomaQrc));

        await File.WriteAllBytesAsync(Path.Combine(qmDir, "孙燕姿 - 我不难过 - 320 - 未完成_qm.qrc"), encryptedPrimary);
        await File.WriteAllBytesAsync(Path.Combine(qmDir, "孙燕姿 - 我不难过 - 320 - 未完成_qmts.qrc"), encryptedTrans);
        await File.WriteAllBytesAsync(Path.Combine(qmDir, "孙燕姿 - 我不难过 - 320 - 未完成_qmRoma.qrc"), encryptedRoma);

        // Pass the parent cache root (_tempRoot) with timeline-less Duration == 0 to verify both
        // QQMusicLyricNew subfolder discovery and filename duration (320s) backfill.
        LrcDocument? resolved = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("我不难过", "孙燕姿", string.Empty, TimeSpan.Zero),
            _tempRoot,
            userOffsetMs: 150);

        Assert.NotNull(resolved);
        Assert.True(resolved.HasSyncedLines);
        Assert.Equal(150, resolved.UserOffsetMs);
        Assert.Equal(TimeSpan.FromSeconds(320), resolved.TrackDuration);
        Assert.Equal(3, resolved.Lines.Count);

        Assert.Equal("我不难过 - 孙燕姿", resolved.Lines[0].PrimaryText);
        Assert.Equal("词：杨明学", resolved.Lines[0].SecondaryText); // [0,0] credits merged without blocking _qmts.qrc!

        Assert.Equal(TimeSpan.FromMilliseconds(31290), resolved.Lines[1].Timestamp);
        Assert.Equal("又站在你家的门口", resolved.Lines[1].PrimaryText);
        Assert.Equal("Standing at your doorway once again", resolved.Lines[1].SecondaryText);

        Assert.Equal(TimeSpan.FromMilliseconds(38120), resolved.Lines[2].Timestamp);
        Assert.Equal("我们重复沉默", resolved.Lines[2].PrimaryText);
        Assert.Equal("We repeat our silence", resolved.Lines[2].SecondaryText);
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_DecryptsKugouKrcWithHashFilenameAndEmbeddedLanguageJson()
    {
        string krcDir = Path.Combine(_tempRoot, "KuGouLyric");
        Directory.CreateDirectory(krcDir);

        const string languageJson = """
            {
              "content": [
                {
                  "type": 0,
                  "lyricContent": [
                    ["kaze", " ga", " fuita"],
                    ["ame", " no", " ai"]
                  ]
                },
                {
                  "type": 1,
                  "lyricContent": [
                    ["//"],
                    ["窗外的天气 像是你多变的表情"]
                  ]
                }
              ]
            }
            """;

        string base64Lang = Convert.ToBase64String(Encoding.UTF8.GetBytes(languageJson));
        string plainKrc =
            "[id:$00000000]\r\n" +
            "[ar:杨丞琳]\r\n" +
            "[ti:雨爱]\r\n" +
            "[total:260292]\r\n" +
            $"[language:{base64Lang}]\r\n" +
            "[0,2000]<0,600,0>雨<600,600,0>爱\r\n" +
            "[16440,4200]<0,300,0>Kaze <300,400,0>ga <700,500,0>fuita\r\n";

        byte[] encryptedKrc = EncryptKrcBytesForTesting(Encoding.UTF8.GetBytes(plainKrc));
        string krcPath = Path.Combine(
            krcDir,
            "杨丞琳 - 雨爱-2592ffa57a2d8b1a16f18d991b7098cd-192391075-00000000.krc");
        await File.WriteAllBytesAsync(krcPath, encryptedKrc);

        LrcDocument? doc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("雨爱", "杨丞琳", string.Empty, TimeSpan.Zero),
            krcDir);

        Assert.NotNull(doc);
        Assert.Equal(TimeSpan.FromMilliseconds(260292), doc.TrackDuration);
        Assert.Equal(2, doc.Lines.Count);
        Assert.Equal("雨爱", doc.Lines[0].PrimaryText);
        Assert.Null(doc.Lines[0].SecondaryText);
        Assert.Equal("Kaze ga fuita", doc.Lines[1].PrimaryText);
        Assert.Equal("窗外的天气 像是你多变的表情", doc.Lines[1].SecondaryText);
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_ParsesNetEaseYrcAndNetEaseJsonPayloads()
    {
        string neteaseDir = Path.Combine(_tempRoot, "NetEase");
        Directory.CreateDirectory(neteaseDir);

        const string yrcContent = """
            {"t":0,"c":[{"tx":"作词 : "},{"tx":"方文山"}]}
            [15240,4120](15240,310,0)故(15550,290,0)事(15840,350,0)的(16190,420,0)小(16610,500,0)黄(17110,480,0)花
            [20100,3500](20100,400,0)从(20500,400,0)出(20900,400,0)生(21300,500,0)那(21800,500,0)年(22300,600,0)就(22900,700,0)飘(23200,400,0)着
            """;

        await File.WriteAllTextAsync(Path.Combine(neteaseDir, "周杰伦 - 晴天.yrc"), yrcContent, Encoding.UTF8);
        await File.WriteAllTextAsync(
            Path.Combine(neteaseDir, "周杰伦 - 晴天_ts.lrc"),
            "[00:15.24]Little yellow flowers of the story\n[00:20.10]Drifting since the year we were born",
            Encoding.UTF8);

        LrcDocument? yrcDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("晴天", "周杰伦", "叶惠美", TimeSpan.FromSeconds(269)),
            neteaseDir);

        Assert.NotNull(yrcDoc);
        Assert.Equal(3, yrcDoc.Lines.Count);
        Assert.Equal("作词 : 方文山", yrcDoc.Lines[0].PrimaryText);
        Assert.Equal("故事的小黄花", yrcDoc.Lines[1].PrimaryText);
        Assert.Equal("Little yellow flowers of the story", yrcDoc.Lines[1].SecondaryText);
        Assert.Equal("从出生那年就飘着", yrcDoc.Lines[2].PrimaryText);

        const string neteaseJson = """
            {
              "yrc": {
                "version": 1,
                "lyric": "[12000,3000](12000,500,0)Hello (12500,600,0)world\n"
              },
              "ytlrc": {
                "version": 1,
                "lyric": "[00:12.00]你好世界\n"
              },
              "code": 200
            }
            """;

        await File.WriteAllTextAsync(Path.Combine(neteaseDir, "Adele - Hello.json"), neteaseJson, Encoding.UTF8);
        LrcDocument? jsonDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("Hello", "Adele", string.Empty, TimeSpan.Zero),
            neteaseDir);

        Assert.NotNull(jsonDoc);
        Assert.Single(jsonDoc.Lines);
        Assert.Equal("Hello world", jsonDoc.Lines[0].PrimaryText);
        Assert.Equal("你好世界", jsonDoc.Lines[0].SecondaryText);

        await File.WriteAllTextAsync(
            Path.Combine(neteaseDir, "纯音乐测试.json"),
            """{"nolyric":true,"code":200}""",
            Encoding.UTF8);

        LrcDocument? instDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("纯音乐测试", string.Empty, string.Empty, TimeSpan.FromSeconds(180)),
            neteaseDir);

        Assert.NotNull(instDoc);
        Assert.True(instDoc.IsInstrumental);
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_SupportsLrcxTtmlSrtAndDoubleAudioExtensions()
    {
        string openDir = Path.Combine(_tempRoot, "OpenFormats");
        Directory.CreateDirectory(openDir);

        // 1. LRCX with [tt] translation and [romaji] skipped + audio double extension + leading track number
        const string lrcx = """
            [00:10.50]夜に駆ける (2019)
            [00:10.50][romaji]yoru ni kakeru
            [00:10.50][tt]向夜晚奔去
            """;
        await File.WriteAllTextAsync(
            Path.Combine(openDir, "01. YOASOBI - 夜に駆ける.flac.lrcx"),
            lrcx,
            Encoding.UTF8);

        LrcDocument? lrcxDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("夜に駆ける", "YOASOBI", string.Empty, TimeSpan.Zero),
            openDir);

        Assert.NotNull(lrcxDoc);
        Assert.Single(lrcxDoc.Lines);
        Assert.Equal("夜に駆ける (2019)", lrcxDoc.Lines[0].PrimaryText);
        Assert.Equal("向夜晚奔去", lrcxDoc.Lines[0].SecondaryText);

        // 2. Apple Music / AMLL TTML with x-translation and x-roman
        const string ttml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata">
              <body>
                <div>
                  <p begin="00:14.250" end="00:18.000">
                    <span begin="00:14.250" end="00:15.000">First </span>
                    <span begin="00:15.000" end="00:18.000">love</span>
                    <span ttm:role="x-translation">初恋</span>
                    <span ttm:role="x-roman">hatsukoi</span>
                  </p>
                </div>
              </body>
            </tt>
            """;
        await File.WriteAllTextAsync(Path.Combine(openDir, "Utada Hikaru - First Love.ttml"), ttml, Encoding.UTF8);

        LrcDocument? ttmlDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("First Love", "Utada Hikaru", string.Empty, TimeSpan.Zero),
            openDir);

        Assert.NotNull(ttmlDoc);
        Assert.Single(ttmlDoc.Lines);
        Assert.Equal(TimeSpan.FromMilliseconds(14250), ttmlDoc.Lines[0].Timestamp);
        Assert.Equal("First love", ttmlDoc.Lines[0].PrimaryText);
        Assert.Equal("初恋", ttmlDoc.Lines[0].SecondaryText);

        // 3. Bilingual SRT cues
        const string srt = """
            1
            00:00:08,400 --> 00:00:12,100
            <i>Stay with me</i>
            请留在我身边
            """;
        await File.WriteAllTextAsync(Path.Combine(openDir, "Miki Matsubara - Stay With Me.srt"), srt, Encoding.UTF8);

        LrcDocument? srtDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("Stay With Me", "Miki Matsubara", string.Empty, TimeSpan.Zero),
            openDir);

        Assert.NotNull(srtDoc);
        Assert.Single(srtDoc.Lines);
        Assert.Equal(TimeSpan.FromMilliseconds(8400), srtDoc.Lines[0].Timestamp);
        Assert.Equal("Stay with me", srtDoc.Lines[0].PrimaryText);
        Assert.Equal("请留在我身边", srtDoc.Lines[0].SecondaryText);
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_ResolvesNetEaseTempMd5AndLegacyWebdata_FromCacheSubfolderEvenWhenLocked()
    {
        LocalFileLyricsProvider.ClearDirectoryIndexCache();

        string cloudMusicRoot = Path.Combine(_tempRoot, "NetEase", "CloudMusic");
        string cacheSubfolder = Path.Combine(cloudMusicRoot, "Cache");
        string tempDir = Path.Combine(cloudMusicRoot, "Temp");
        string webdataFileDir = Path.Combine(cloudMusicRoot, "webdata", "file");
        string legacyLyricDir = Path.Combine(cloudMusicRoot, "webdata", "lyric");

        Directory.CreateDirectory(Path.Combine(cacheSubfolder, "Cache"));
        Directory.CreateDirectory(tempDir);
        Directory.CreateDirectory(webdataFileDir);
        Directory.CreateDirectory(legacyLyricDir);

        const string songId1 = "1384450197";
        string md5Song1 = LocalFileLyricsProvider.ComputeAsciiMd5HexLower(songId1);
        Assert.Equal("cb2b8e22ddea723c632ccc8be9f597e8", md5Song1);

        const string songIdLegacy = "5242612";
        const string songIdFmInst = "3312508535";
        string md5FmInst = LocalFileLyricsProvider.ComputeAsciiMd5HexLower(songIdFmInst);
        Assert.Equal("35aa752ad043f8bcc3c229583c78f32d", md5FmInst);

        const string playingListJson = """
            {
              "list": [
                {
                  "id": "1384450197",
                  "track": {
                    "id": "1384450197",
                    "name": "Stay Awake",
                    "duration": 214400,
                    "artists": [
                      { "id": "1001", "name": "Nuowen" },
                      { "id": "1002", "name": "Qingyang" }
                    ],
                    "album": { "id": "9001", "name": "Midnight Tape" }
                  }
                },
                {
                  "id": "5242612",
                  "track": {
                    "id": "5242612",
                    "name": "旧版缓存曲",
                    "duration": 198000,
                    "artists": [
                      { "id": "2001", "name": "测试歌手" }
                    ]
                  }
                }
              ]
            }
            """;

        const string fmPlayJson = """
            {
              "currentIndex": 0,
              "queue": [
                {
                  "id": 3312508535,
                  "name": "夜色纯音乐",
                  "duration": 255600,
                  "artists": [
                    { "name": "赵海洋" }
                  ]
                }
              ]
            }
            """;

        const string tempSong1Payload = """
            {
              "code": 200,
              "noLyric": false,
              "lrc": {
                "version": 25,
                "lyric": "{\"t\":0,\"c\":[{\"tx\":\"作词: \"},{\"tx\":\"Nuowen\"}]}\n[00:02.366]Lately I want to stay awake\n[00:04.866]Before these days fade away\n"
              },
              "tlyric": {
                "version": 10,
                "lyric": "[00:02.366]最近我想保持清醒\n[00:04.866]趁美好时光尚未散去\n"
              },
              "romalrc": {
                "version": 5,
                "lyric": "[00:02.366]roma line should be ignored\n"
              }
            }
            """;

        const string tempInstPayload = """
            {
              "code": 200,
              "noLyric": true
            }
            """;

        const string legacySongPayload = """
            {
              "lyric": "[00:10.28]旧版第一行歌词\n[00:15.40]旧版第二行歌词\n"
            }
            """;

        string playingListPath = Path.Combine(webdataFileDir, "playingList");
        string tempSong1Path = Path.Combine(tempDir, md5Song1);

        await File.WriteAllTextAsync(playingListPath, playingListJson, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(webdataFileDir, "fmPlay"), fmPlayJson, Encoding.UTF8);
        await File.WriteAllTextAsync(tempSong1Path, tempSong1Payload, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(tempDir, md5FmInst), tempInstPayload, Encoding.UTF8);
        await File.WriteAllTextAsync(Path.Combine(legacyLyricDir, songIdLegacy), legacySongPayload, Encoding.UTF8);

        // Hold open write handles with FileShare.ReadWrite to simulate running cloudmusic.exe.
        await using var lockPlayingList = new FileStream(
            playingListPath,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);
        await using var lockTempLyric = new FileStream(
            tempSong1Path,
            FileMode.Open,
            FileAccess.ReadWrite,
            FileShare.ReadWrite);

        // Pass CloudMusic\Cache (the directory shown in NetEase CloudMusic's settings UI).
        LrcDocument? doc1 = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("Stay Awake", "Nuowen / Qingyang", "Midnight Tape", TimeSpan.Zero),
            cacheSubfolder);

        Assert.NotNull(doc1);
        Assert.True(doc1.HasSyncedLines);
        Assert.Equal(TimeSpan.FromSeconds(214), doc1.TrackDuration);
        Assert.Equal(3, doc1.Lines.Count);
        Assert.Equal("作词: Nuowen", doc1.Lines[0].PrimaryText);
        Assert.Equal("Lately I want to stay awake", doc1.Lines[1].PrimaryText);
        Assert.Equal("最近我想保持清醒", doc1.Lines[1].SecondaryText);
        Assert.Equal("Before these days fade away", doc1.Lines[2].PrimaryText);
        Assert.Equal("趁美好时光尚未散去", doc1.Lines[2].SecondaryText);

        // Personal FM camelCase "noLyric": true instrumental detection.
        LrcDocument? instDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("夜色纯音乐", "赵海洋", string.Empty, TimeSpan.Zero),
            cacheSubfolder);

        Assert.NotNull(instDoc);
        Assert.True(instDoc.IsInstrumental);
        Assert.Equal(TimeSpan.FromSeconds(256), instDoc.TrackDuration);

        // Legacy NetEase 2.x webdata\lyric\<songId> fallback.
        LrcDocument? legacyDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("旧版缓存曲", "测试歌手", string.Empty, TimeSpan.FromSeconds(198)),
            cacheSubfolder);

        Assert.NotNull(legacyDoc);
        Assert.Equal(2, legacyDoc.Lines.Count);
        Assert.Equal("旧版第一行歌词", legacyDoc.Lines[0].PrimaryText);
    }

    [Fact]
    public async Task TryResolveLocalLyricsAsync_SupportsSemicolonSeparatedFoldersAndConfiguredPriorityOrder()
    {
        LocalFileLyricsProvider.ClearDirectoryIndexCache();

        string folderA = Path.Combine(_tempRoot, "FolderA");
        string folderB = Path.Combine(_tempRoot, "FolderB");
        Directory.CreateDirectory(folderA);
        Directory.CreateDirectory(folderB);

        // Shared song in both folders: FolderA should win when configured first.
        await File.WriteAllTextAsync(
            Path.Combine(folderA, "陈奕迅 - 十年 - 205 - 黑白灰_qm.lrc"),
            "[00:10.00]来自目录A的十年",
            Encoding.UTF8);
        await File.WriteAllTextAsync(
            Path.Combine(folderB, "陈奕迅 - 十年 - 205 - 黑白灰_qm.lrc"),
            "[00:10.00]来自目录B的十年",
            Encoding.UTF8);

        // Exclusive song only in FolderB.
        await File.WriteAllTextAsync(
            Path.Combine(folderB, "王菲 - 红豆.lrc"),
            "[00:15.00]还没好好地感受",
            Encoding.UTF8);

        string combined = LocalFileLyricsProvider.AppendConfiguredFolder($" \"{folderA}\" ； ", folderB);
        combined = LocalFileLyricsProvider.AppendConfiguredFolder(combined, folderA); // Deduplicated
        Assert.Equal([folderA, folderB], LocalFileLyricsProvider.SplitConfiguredFolders(combined));

        LrcDocument? sharedDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("十年", "陈奕迅", "黑白灰", TimeSpan.Zero),
            combined);
        Assert.NotNull(sharedDoc);
        Assert.Equal("来自目录A的十年", sharedDoc.Lines[0].PrimaryText);

        LrcDocument? secondFolderDoc = await LocalFileLyricsProvider.TryResolveLocalLyricsAsync(
            new LyricsQuery("红豆", "王菲", string.Empty, TimeSpan.Zero),
            combined);
        Assert.NotNull(secondFolderDoc);
        Assert.Equal("还没好好地感受", secondFolderDoc.Lines[0].PrimaryText);
    }

    [Fact]
    public void DetectInstalledPlayerCaches_ResolvesQqIni_KuGouIni_FixedDrives_AndNetEaseLayout()
    {
        string fakeProfile = Path.Combine(_tempRoot, "Users", "TestUser");
        string roaming = Path.Combine(fakeProfile, "AppData", "Roaming");
        string local = Path.Combine(fakeProfile, "AppData", "Local");
        string driveF = Path.Combine(_tempRoot, "DriveF");
        string driveD = Path.Combine(_tempRoot, "DriveD");

        // 1. QQMusic WebkitCachePath.ini -> DriveF\QQMusicCache\QQMusicLyricNew
        string qmLyricDir = Path.Combine(driveF, "QQMusicCache", "QQMusicLyricNew");
        Directory.CreateDirectory(qmLyricDir);
        string qmConfigDir = Path.Combine(roaming, "Tencent", "QQMusic");
        Directory.CreateDirectory(qmConfigDir);
        File.WriteAllText(
            Path.Combine(qmConfigDir, "WebkitCachePath.ini"),
            $"[WebkitCache]\r\nPath={Path.Combine(driveF, "QQMusicCache", "WebkitCache2")}\r\n",
            Encoding.UTF8);

        // 2. KuGou8 KuGou.ini DownloadPath -> DriveF\KuGou\Lyric + DriveD\KuGouTemp\Lyric fallback
        string kgLyricDir1 = Path.Combine(driveF, "KuGou", "Lyric");
        string kgLyricDir2 = Path.Combine(driveD, "KuGouTemp", "Lyric");
        Directory.CreateDirectory(kgLyricDir1);
        Directory.CreateDirectory(kgLyricDir2);
        string kgConfigDir = Path.Combine(roaming, "KuGou8");
        Directory.CreateDirectory(kgConfigDir);
        File.WriteAllText(
            Path.Combine(kgConfigDir, "KuGou.ini"),
            $"[DownloadConfigSection]\r\nDownloadPath={Path.Combine(driveF, "KuGou")}\r\nTempPath={Path.Combine(driveF, "KuGou", "Temp")}\r\n",
            Encoding.UTF8);

        // 3. NetEase CloudMusic layout -> AppData\Local\NetEase\CloudMusic\Cache
        string neRoot = Path.Combine(local, "NetEase", "CloudMusic");
        string neCache = Path.Combine(neRoot, "Cache");
        string neWebFile = Path.Combine(neRoot, "webdata", "file");
        Directory.CreateDirectory(neCache);
        Directory.CreateDirectory(neWebFile);
        File.WriteAllText(Path.Combine(neWebFile, "playingList"), "{\"list\":[]}", Encoding.UTF8);

        IReadOnlyList<DetectedPlayerLyricsCache> detected = LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(
            userProfilePath: fakeProfile,
            roamingAppDataPath: roaming,
            localAppDataPath: local,
            fixedDriveRoots: [driveF, driveD]);

        Assert.Equal(4, detected.Count);
        Assert.Equal(new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.QqMusic, qmLyricDir), detected[0]);
        Assert.Equal(new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.KuGouMusic, kgLyricDir1), detected[1]);
        Assert.Equal(new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.KuGouMusic, kgLyricDir2), detected[2]);
        Assert.Equal(new DetectedPlayerLyricsCache(DetectedLyricsPlayerKind.NetEaseCloudMusic, neCache), detected[3]);

        // Empty profile with no installed players returns empty cleanly.
        string emptyRoot = Path.Combine(_tempRoot, "EmptyEnv");
        Directory.CreateDirectory(emptyRoot);
        IReadOnlyList<DetectedPlayerLyricsCache> none = LocalLyricsCacheAutoDetector.DetectInstalledPlayerCaches(
            userProfilePath: emptyRoot,
            roamingAppDataPath: emptyRoot,
            localAppDataPath: emptyRoot,
            fixedDriveRoots: [emptyRoot]);
        Assert.Empty(none);
    }

    private static byte[] EncryptKrcBytesForTesting(ReadOnlySpan<byte> utf8PlainBytes)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write(utf8PlainBytes);
            }

            compressed = ms.ToArray();
        }

        ReadOnlySpan<byte> key = LocalLyricsFormatDecoder.KrcXorKey;
        byte[] output = new byte[4 + compressed.Length];
        LocalLyricsFormatDecoder.Krc1Magic.CopyTo(output);
        for (int i = 0; i < compressed.Length; i++)
        {
            output[4 + i] = (byte)(compressed[i] ^ key[i & 0x0F]);
        }

        return output;
    }

    private static byte[] EncryptLocalQmcQrcBytesForTesting(ReadOnlySpan<byte> utf8PlainBytes)
    {
        byte[] compressed;
        using (var ms = new MemoryStream())
        {
            using (var zs = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zs.Write(utf8PlainBytes);
            }

            compressed = ms.ToArray();
        }

        int paddedLen = (compressed.Length + 7) & ~7;
        Array.Resize(ref compressed, paddedLen);

        ulong[] k3Enc = LocalLyricsFormatDecoder.BuildQqDesSubkeys("!@#)(*$%"u8, encrypt: true);
        ulong[] k2Dec = LocalLyricsFormatDecoder.BuildQqDesSubkeys("123ZXC!@"u8, encrypt: false);
        ulong[] k1Enc = LocalLyricsFormatDecoder.BuildQqDesSubkeys("!@#)(NHL"u8, encrypt: true);

        for (int offset = 0; offset < compressed.Length; offset += 8)
        {
            Span<byte> block = compressed.AsSpan(offset, 8);
            ulong state = BinaryPrimitives.ReadUInt64LittleEndian(block);
            state = LocalLyricsFormatDecoder.QqDesTransformBlock(state, k3Enc);
            state = LocalLyricsFormatDecoder.QqDesTransformBlock(state, k2Dec);
            state = LocalLyricsFormatDecoder.QqDesTransformBlock(state, k1Enc);
            BinaryPrimitives.WriteUInt64LittleEndian(block, state);
        }

        ReadOnlySpan<byte> prefix = "[offset:0]\n"u8;
        byte[] output = new byte[prefix.Length + compressed.Length];
        prefix.CopyTo(output);
        compressed.CopyTo(output.AsSpan(prefix.Length));

        ReadOnlySpan<byte> qmcKey = LocalLyricsFormatDecoder.Qmc1StaticKey;
        for (int i = 0; i < output.Length; i++)
        {
            int maskIndex = i > 0x7FFF ? ((i % 0x7FFF) & 0x7F) : (i & 0x7F);
            output[i] ^= qmcKey[maskIndex];
        }

        return output;
    }
}
