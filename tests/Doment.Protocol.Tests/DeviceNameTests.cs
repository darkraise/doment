using System.Text;
using Doment.Protocol.Secure;

namespace Doment.Protocol.Tests;

public sealed class DeviceNameTests
{
    public static TheoryData<string> Accepted => ["laptop", "my laptop", new string('é', 32)];

    public static TheoryData<string> Refused => [.. PairingFormatTests.BadNames.Select(n => n.Label)];

    [Theory]
    [MemberData(nameof(Accepted))]
    public void Rules(string name)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(name);

        Assert.True(DeviceName.IsValid(utf8));
        Assert.Equal(utf8, DeviceName.FromText(name));
    }

    [Fact]
    public void RulesAcceptSixtyFourBytesOfTwoByteCharacters()
    {
        Assert.Equal(64, Encoding.UTF8.GetByteCount(new string('é', 32)));
        Assert.False(DeviceName.IsValid(Encoding.UTF8.GetBytes(new string('é', 33))));
    }

    [Theory]
    [MemberData(nameof(Refused))]
    public void RulesRefuseThePairingRejections(string label)
    {
        byte[] name = PairingFormatTests.BadNames.Single(n => n.Label == label).Name;

        Assert.False(DeviceName.IsValid(name));
    }

    [Fact]
    public void FromTextRefusesAFormatCharacter()
    {
        Assert.Empty(DeviceName.FromText("bad‮name"));
    }

    [Fact]
    public void FromMachineNameCutsOnACharacterBoundary()
    {
        string machine = new string('a', 63) + "€éé";
        Assert.Equal(70, Encoding.UTF8.GetByteCount(machine));

        byte[] name = DeviceName.FromMachineName(machine);

        Assert.True(name.Length <= 64);
        Assert.True(DeviceName.IsValid(name));
        Assert.Equal(Encoding.UTF8.GetBytes(new string('a', 63)), name);
    }

    [Fact]
    public void FromMachineNameRemovesRefusedCharacters()
    {
        Assert.Equal(Encoding.UTF8.GetBytes("hostname"), DeviceName.FromMachineName("host\u0007name"));
    }
}
