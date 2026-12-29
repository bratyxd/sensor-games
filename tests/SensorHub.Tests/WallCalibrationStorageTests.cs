using System;
using System.IO;
using System.Text;
using BringEngine.Core.Memory;
using SensorGame.Sdk.Wall;
using Xunit;

namespace SensorHub.Tests;

[Collection("NativeMemory")]
public sealed class WallCalibrationStorageTests : IDisposable
{
    private readonly string _tempRoot;

    public WallCalibrationStorageTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), "SensorHubTests_WallCal_" + Guid.NewGuid().ToString("N"));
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
    public unsafe void WallPulseSchemaV1_LoadsAtomicSaves_AndRecoversFromBakOnCorruption()
    {
        string calPath = Path.Combine(_tempRoot, "lidar_calibration.json");
        var arena = LinearArena.Create(256 * 1024, StringId.Hash("WallCalTest").Value);

        try
        {
            // Build an exact WallPulse schemaVersion 1 JSON file with 720 bgMinDistMm bins
            var sb = new StringBuilder(8192);
            sb.Append("{\n");
            sb.Append("  \"schemaVersion\": 1,\n");
            sb.Append("  \"mountSide\": 1,\n");
            sb.Append("  \"centerXMm\": 12.5,\n");
            sb.Append("  \"centerYMm\": 640.0,\n");
            sb.Append("  \"rightX\": 1.0,\n");
            sb.Append("  \"rightY\": 0.0,\n");
            sb.Append("  \"downX\": 0.0,\n");
            sb.Append("  \"downY\": -1.0,\n");
            sb.Append("  \"wallWidthMm\": 2400.0,\n");
            sb.Append("  \"wallHeightMm\": 1350.0,\n");
            sb.Append("  \"comPort\": \"COM3\",\n");
            sb.Append("  \"bgCaptured\": true,\n");
            sb.Append("  \"bgMinDistMm\": [");
            for (int i = 0; i < LidarDetectorState.AngleBins; i++)
            {
                if (i > 0)
                {
                    sb.Append(',');
                }

                sb.Append((3500.0f + (i % 10)).ToString("F1", System.Globalization.CultureInfo.InvariantCulture));
            }

            sb.Append("]\n}\n");
            File.WriteAllText(calPath, sb.ToString(), Encoding.UTF8);

            WallCalibration cal = WallCalibration.Default();
            FixedString64 port = FixedString64.From("AUTO");
            LidarDetectorState detector = LidarDetectorState.Create(ref arena);

            bool ok = WallCalibrationStorage.LoadSharedCalibrationFromPath(calPath, ref cal, ref port, ref detector);

            Assert.True(ok);
            Assert.Equal(WallCalibration.MountBottom, cal.MountSide);
            Assert.Equal(2400f, cal.WallWidthMm, precision: 2);
            Assert.Equal(1350f, cal.WallHeightMm, precision: 2);
            Assert.Equal("COM3", port.ToString());
            Assert.Equal((byte)1, detector.BgCaptured);
            Assert.Equal(3500.0f, detector.BgMinDistMm[0], precision: 1);
            Assert.Equal(3505.0f, detector.BgMinDistMm[5], precision: 1);

            // Atomic save creates .bak and round-trips cleanly
            cal.WallWidthMm = 2800f;
            Assert.True(WallCalibrationStorage.SaveSharedCalibrationAtomicToPath(calPath, in cal, in port, in detector));
            // Save a second time so .bak has the 2800mm version too
            cal.WallWidthMm = 3100f;
            Assert.True(WallCalibrationStorage.SaveSharedCalibrationAtomicToPath(calPath, in cal, in port, in detector));
            Assert.True(File.Exists(calPath + ".bak"));

            // Corrupt primary file -> verify automatic fallback to .bak!
            File.WriteAllText(calPath, "{ corrupted primary json !!!");

            WallCalibration recoveredCal = WallCalibration.Default();
            FixedString64 recoveredPort = FixedString64.From("AUTO");
            LidarDetectorState recoveredDet = LidarDetectorState.Create(ref arena);

            bool recoveredOk = WallCalibrationStorage.LoadSharedCalibrationFromPath(
                calPath, ref recoveredCal, ref recoveredPort, ref recoveredDet);

            Assert.True(recoveredOk);
            Assert.Equal(2800f, recoveredCal.WallWidthMm, precision: 2);
            Assert.Equal("COM3", recoveredPort.ToString());
            Assert.Equal((byte)1, recoveredDet.BgCaptured);
        }
        finally
        {
            arena.Dispose();
        }
    }
}
