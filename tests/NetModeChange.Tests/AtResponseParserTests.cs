using NetModeChange.Services;
using Xunit;

namespace NetModeChange.Tests;

public sealed class AtResponseParserTests
{
    [Fact]
    public void ParseCommandResult_StripsEchoAndParsesOk()
    {
        var raw = "AT+QCFG=\"usbnet\"\r\n+QCFG: \"usbnet\",3\r\n\r\nOK\r\n";
        var result = AtResponseParser.ParseCommandResult("AT+QCFG=\"usbnet\"", raw);

        Assert.True(result.IsOk);
        Assert.False(result.IsError);
        Assert.Null(result.ErrorMessage);
        Assert.Single(result.Lines);
        Assert.Equal("+QCFG: \"usbnet\",3", result.Lines[0]);
        Assert.Equal(3, AtResponseParser.ParseUsbNetValue(result.Lines));
    }

    [Theory]
    [InlineData("OK", false)] // Incomplete without trailing CR/LF
    [InlineData("OK\r\n", true)]
    [InlineData("\r\nERROR\r", true)]
    [InlineData("+CME ERROR: 10", false)]
    [InlineData("+CME ERROR: 10\r\n", true)]
    [InlineData("+CMS ERROR: 500\n", true)]
    [InlineData("COMMAND NOT SUPPORT\r\n", true)]
    [InlineData("+QCFG: \"usbnet\",1\r\n", false)]
    public void HasTerminalLine_RequiresCompleteTerminalToken(string text, bool expected)
    {
        Assert.Equal(expected, AtResponseParser.HasTerminalLine(text));
    }

    [Fact]
    public void ParseAti_IgnoresUnsolicitedBootLines()
    {
        var lines = new[] { "RDY", "APP RDY", "Quectel", "EC200A", "Revision: EC200ACNLAR01A08M16" };
        var (manufacturer, model, revision) = AtResponseParser.ParseAti(lines);

        Assert.Equal("Quectel", manufacturer);
        Assert.Equal("EC200A", model);
        Assert.Equal("EC200ACNLAR01A08M16", revision);
    }

    [Fact]
    public void ParseSupportedUsbNetModes_SupportsListsAndRanges()
    {
        var lines = new[]
        {
            "+QCFG: \"nat\",(0,1)",
            "+QCFG: \"usbnet\",(1,3,5)",
        };
        Assert.Equal([1, 3, 5], AtResponseParser.ParseSupportedUsbNetModes(lines));

        var rangeLines = new[] { "+QCFG: \"usbnet\",(0-3,5)" };
        Assert.Equal([0, 1, 2, 3, 5], AtResponseParser.ParseSupportedUsbNetModes(rangeLines));
    }

    [Fact]
    public void ParseNetDevCtl_HandlesThreeAndFourFields()
    {
        var three = AtResponseParser.ParseNetDevCtl(["+QNETDEVCTL: 3,1,1"]);
        Assert.NotNull(three);
        Assert.Equal(3, three!.Operation);
        Assert.Equal(1, three.Cid);
        Assert.Equal(1, three.UrcEnable);
        Assert.Equal(0, three.State);

        var four = AtResponseParser.ParseNetDevCtl(["+QNETDEVCTL: 1,1,1,1"]);
        Assert.NotNull(four);
        Assert.Equal(1, four!.State);
        Assert.Contains("已拨号在线", four.Description);
    }

    [Theory]
    [InlineData("+CPIN: READY\r\nOK\r\n", "SIM 已就绪")]
    [InlineData("+CPIN: SIM PIN\r\nOK\r\n", "需要 SIM PIN")]
    [InlineData("+CME ERROR: SIM not inserted\r\n", "未插 SIM 卡")]
    [InlineData("+CME ERROR: 10\r\n", "未插 SIM 卡")]
    [InlineData("+CME ERROR: 13\r\n", "SIM 卡异常")]
    [InlineData("+CME ERROR: 100\r\n", "SIM 异常 (+CME ERROR: 100)")]
    [InlineData("+CME ERROR: 103\r\n", "SIM 异常 (+CME ERROR: 103)")]
    [InlineData("+CME ERROR: 132\r\n", "SIM 异常 (+CME ERROR: 132)")]
    public void ParseSimStatus_MatchesExactCmeErrorCodesWithoutFalsePositives(string raw, string expected)
    {
        var cmdResult = AtResponseParser.ParseCommandResult("AT+CPIN?", raw);
        Assert.Equal(expected, AtResponseParser.ParseSimStatus(cmdResult));
    }
}
