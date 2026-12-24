using System.Diagnostics;
using System.Runtime.InteropServices;
using POE2Radar.Core;
using POE2Radar.Core.Game;
using Xunit;

namespace POE2Radar.Core.Tests;

public sealed class ReadPositionTests
{
    [Fact]
    public void ReadPosition_GivesTheCurrentPlace_AndNothingWhenTheComponentHasANewOwner()
    {
        using var process = ProcessHandle.AttachToProcess(Environment.ProcessId, Process.GetCurrentProcess().ProcessName);
        Assert.NotNull(process);
        var reader = new MemoryReader(process);
        const nint entity = 0x12340000;
        var render = Marshal.AllocHGlobal(0x400);
        try
        {
            Marshal.Copy(new byte[0x400], 0, render, 0x400);
            Marshal.WriteIntPtr(render + Poe2.Render.Owner, entity);
            Marshal.Copy(new[] { 100 * Poe2.WorldToGridRatio, 200 * Poe2.WorldToGridRatio, 5f }, 0, render + Poe2.Render.CurrentWorldPosition, 3);
            Marshal.Copy(new[] { -70f }, 0, render + Poe2.Render.TerrainHeight, 1);
            Marshal.Copy(new[] { 30f, 30f, 95f }, 0, render + Poe2.Render.ModelBounds, 3);

            var now = Poe2Live.ReadPosition(reader, entity, render);
            Assert.NotNull(now);
            Assert.Equal(100f, now.Value.Grid.X, 3);
            Assert.Equal(200f, now.Value.Grid.Y, 3);
            Assert.Equal(-70f, now.Value.TerrainHeight);
            Assert.Equal(5f, now.Value.World.Z);
            Assert.Equal(-90f, now.Value.Head);

            Assert.Null(Poe2Live.ReadPosition(reader, entity + 0x10, render));
            Assert.Null(Poe2Live.ReadPosition(reader, entity, 0));
        }
        finally
        {
            Marshal.FreeHGlobal(render);
        }
    }
}
