// 透传视图只消费完整分隔符；HEX 视图保持原始字节。
using CommunicationKernel.UI.WebMaster.Services;

namespace CommunicationKernel.Tests.WebMaster;

[TestClass]
public sealed class RawTrafficBufferTests
{
    [TestMethod]
    public void LatestValueAdvancesOnlyWhenAFrameIsComplete()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append("A\r\nB"u8.ToArray());
        var view = buffer.View(false, [], "\r\n"u8);
        Assert.AreEqual("A", view.Latest);
        Assert.AreEqual(3L, view.CompleteThrough);
        buffer.Append("\r"u8.ToArray());
        Assert.AreEqual(3L, buffer.View(false, [], "\r\n"u8).CompleteThrough);
        buffer.Append("\n"u8.ToArray());
        Assert.AreEqual("B", buffer.View(false, [], "\r\n"u8).Latest);
    }

    [TestMethod]
    public void SplitDelimiterAndMultipleLinesSurviveDisplaySwitch()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append([2, 65, 13]);
        Assert.AreEqual("", buffer.View(false, [], "\r\n"u8).Display);
        buffer.Append([10, 66, 13, 10]);
        Assert.AreEqual("420D0A", buffer.View(true, [], "\r\n"u8).Display);
        Assert.AreEqual("0A420D0A", buffer.View(true, [], []).Display);
    }

    [TestMethod]
    public void OverflowDropsPartialLineAndKeepsNextCompleteLine()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append(new byte[32769]);
        buffer.Append([13, 10, 65, 13, 10]);
        Assert.AreEqual("A", buffer.View(false, [], "\r\n"u8).Display);
    }

    [TestMethod]
    public void MultiByteMarkersAcrossReadsAndMultipleMessages()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append([255, 2]);
        buffer.Append([1, 65, 3]);
        Assert.AreEqual("", buffer.View(false, [2, 1], [3, 4]).Display);
        buffer.Append([4, 2, 1, 66, 3, 4, 2, 1, 67]);
        Assert.AreEqual("B", buffer.View(false, [2, 1], [3, 4]).Display);
        Assert.AreEqual("0201420304", buffer.View(true, [2, 1], [3, 4]).Display);
    }

    [TestMethod]
    public void OnlyStartClosesAtNextStartAndEmptyMarkersShowRawData()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append("noise##A##B#"u8.ToArray());
        Assert.AreEqual("A", buffer.View(false, "##"u8, []).Display);
        buffer.Append("#"u8.ToArray());
        Assert.AreEqual("B", buffer.View(false, "##"u8, []).Display);
        Assert.AreEqual("#", buffer.View(false, [], []).Display);
    }

    [TestMethod]
    public void EndMarkerAtWindowBoundaryPreservesFirstCompleteFrame()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append(new byte[65535]);
        buffer.Append([13, 10, 65, 13, 10]);
        buffer.Append(new byte[32765]);
        Assert.AreEqual("A", buffer.View(false, [], "\r\n"u8).Display);
    }

    [TestMethod]
    public void UnframedReadsReplaceEvenWhenTheNextMessageIsShorter()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append("previous"u8.ToArray());
        buffer.Append("短"u8.ToArray());
        buffer.Append([]);
        Assert.AreEqual("短", buffer.View(false, [], []).Display);
        Assert.AreEqual("E79FAD", buffer.View(true, [], []).Display);
    }

    [TestMethod]
    public void IncompleteFrameCannotEraseTheLastValueWhenTheBufferWraps()
    {
        var buffer = new RawTrafficBuffer();
        buffer.Append("A\r\n"u8.ToArray());
        Assert.AreEqual("A", buffer.View(false, [], "\r\n"u8).Display);
        buffer.Append(new byte[70_000]);
        var held = buffer.View(true, [], "\r\n"u8);
        Assert.AreEqual("410D0A", held.Display);
        Assert.AreEqual(3L, held.CompleteThrough);
        buffer.Append("\r\nB\r\nC"u8.ToArray());
        Assert.AreEqual("B", buffer.View(false, [], "\r\n"u8).Display);
    }

    [TestMethod]
    public void SendWrapsTextOrBinaryExactlyOnce()
    {
        var start = RawTrafficBuffer.Delimiter("00 FF");
        var end = RawTrafficBuffer.Delimiter("text:尾 ");
        CollectionAssert.AreEqual(new byte[] { 0, 255, 65, 0xE5, 0xB0, 0xBE, 32 },
            RawTrafficBuffer.BuildMessage("A", false, start, end));
        CollectionAssert.AreEqual(new byte[] { 0, 255, 0, 13 },
            RawTrafficBuffer.BuildMessage("00 0D", true, start, []));
        CollectionAssert.AreEqual(new byte[] { 65, 13 }, RawTrafficBuffer.BuildMessage("A\r", false, [], []));
        Assert.ThrowsExactly<FormatException>(() => RawTrafficBuffer.Delimiter("0 X"));
    }

    [TestMethod]
    public void PerDeviceSettingsSurviveReload()
    {
        string dir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        string path = Path.Combine(dir, "profiles.json");
        try
        {
            var store = new RawTerminalSettingsStore(path, new AppLogStore());
            var first = new RawTerminalSettings("A", "02", "03", "", "0D", false);
            Assert.IsNull(store.Save(first));
            var loaded = new RawTerminalSettingsStore(path, new AppLogStore());
            Assert.AreEqual(first, loaded.Get("a"));
            Assert.AreEqual(new RawTerminalSettings("B"), loaded.Get("B"));
        }
        finally { if (File.Exists(path)) File.Delete(path); if (Directory.Exists(dir)) Directory.Delete(dir); }
    }
}
