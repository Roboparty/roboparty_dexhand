using System.Numerics;
using RpHand.Core.Constants;
using RpHand.Core.Services;
using Xunit;

namespace RpHand.Tests;

public class ResourceLoaderTests
{
    [Fact]
    public void LoadCsvParamsAndSdoMap_MatchesExpectedCountsAndBindings()
    {
        string assetsDir = ResourceLoader.GetAssetsDir();
        Assert.True(Directory.Exists(assetsDir), $"Assets dir missing: {assetsDir}");

        // Verify legacy unapproved duplicates were NOT copied
        Assert.False(Directory.Exists(Path.Combine(assetsDir, "models", "DH116S")));
        Assert.False(File.Exists(Path.Combine(assetsDir, "model_DH116S_model_config.yaml")));
        Assert.True(File.Exists(Path.Combine(assetsDir, "models", "hand_landmarker.task")));
        Assert.True(File.Exists(Path.Combine(assetsDir, "rphand.ico")));

        var sdoMap = ResourceLoader.LoadSdoAddressMap(assetsDir);
        Assert.Equal(1568, sdoMap.Count);

        var paramsList = ResourceLoader.LoadDh116sParams(assetsDir);
        Assert.Equal(257, paramsList.Count);

        // Verify first param P00.00 maps to 0x2000..0x2140 subindex 0x01
        var p0 = paramsList[0];
        Assert.Equal("P00.00", p0.PCode);
        Assert.Equal(6, p0.SdoAxisIndices.Length);
        Assert.Equal(0x2000, p0.SdoAxisIndices[0]);
        Assert.Equal(0x2140, p0.SdoAxisIndices[5]);
        Assert.Equal(1, p0.SdoSubIndex);
    }

    [Fact]
    public void LoadPresetGestures_Loads12GesturesWithSafetyMetadata()
    {
        var gestures = ResourceLoader.LoadPresetGestures();
        Assert.Equal(12, gestures.Count);
        Assert.Contains(3, HandConstants.DisabledGestureIds);
        Assert.Contains(1, HandConstants.CautionGestures);
        Assert.Contains(4, HandConstants.CautionGestures);
        Assert.All(gestures, g => Assert.NotEmpty(g.Actions));
    }

    [Fact]
    public void LoadUrdfModelsAndStlMeshes_RightAndLeft_WithExactForwardKinematics()
    {
        var right = ResourceLoader.LoadUrdfModel("DH116S", "Right");
        var left = ResourceLoader.LoadUrdfModel("DH116S", "Left");

        Assert.Equal(17, right.Links.Count);
        Assert.Equal(17, right.VisualLinkCount);
        Assert.Equal(["finger11", "finger12", "finger21", "finger31", "finger41", "finger51"], right.ActiveJoints);
        Assert.Equal(Vector3.Zero, right.RootRotationDeg);

        Assert.Equal(17, left.Links.Count);
        Assert.Equal(17, left.VisualLinkCount);
        Assert.Equal(new Vector3(0f, 0f, 180f), left.RootRotationDeg);

        // Load all 17 STL meshes for Right and Left
        foreach (var model in new[] { right, left })
        {
            int loadedMeshes = 0;
            foreach (var link in model.Links.Values)
            {
                foreach (var vis in link.Visuals)
                {
                    Assert.True(File.Exists(vis.StlPath), $"Missing STL: {vis.StlPath}");
                    var mesh = ResourceLoader.LoadStlMesh(vis.StlPath);
                    Assert.NotNull(mesh);
                    Assert.True(mesh!.VertexCount > 0);
                    Assert.Equal(mesh.VertexCount * 3, mesh.Vertices.Length);
                    Assert.Equal(mesh.VertexCount * 3, mesh.Normals.Length);
                    loadedMeshes++;
                }
            }
            Assert.Equal(17, loadedMeshes);
        }

        // Verify exact FK world positions match Python resources.py ground truth to 1e-5 m
        var tf0 = ResourceLoader.ComputeUrdfWorldTransforms(right, [0, 0, 0, 0, 0, 0]);
        var tf5000 = ResourceLoader.ComputeUrdfWorldTransforms(right, [5000, 5000, 5000, 5000, 5000, 5000]);

        Vector3 f23At0 = tf0["finger23_link"].Translation;
        Assert.InRange(MathF.Abs(f23At0.X - 0.02874718f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f23At0.Y - 0.00015373f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f23At0.Z - 0.11131896f), 0f, 1e-5f);

        Vector3 f23At5000 = tf5000["finger23_link"].Translation;
        Assert.InRange(MathF.Abs(f23At5000.X - 0.02800269f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f23At5000.Y - (-0.01506226f)), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f23At5000.Z - 0.10307570f), 0f, 1e-5f);

        Vector3 f14At5000 = tf5000["finger14_link"].Translation;
        Assert.InRange(MathF.Abs(f14At5000.X - 0.03941951f), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f14At5000.Y - (-0.04226099f)), 0f, 1e-5f);
        Assert.InRange(MathF.Abs(f14At5000.Z - 0.07313191f), 0f, 1e-5f);

        // Verify ComputeScreenDragAxis returns normalized 2D unit vector
        var (ux, uy) = ResourceLoader.ComputeScreenDragAxis(
            right, axisIndex: 2, yawDeg: 0, pitchDeg: 10, distance: 0.35,
            target: new Vector3(0, 0, 0.08f), width: 800, height: 600,
            positionsCounts: [0, 0, 0, 0, 0, 0]);
        Assert.InRange(Math.Sqrt(ux * ux + uy * uy), 0.999, 1.001);
    }
}
