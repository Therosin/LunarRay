using System.Numerics;
using LunarRay.Core.Mesher;
using LunarRay.Core.Renderer;
using LunarRay.Core.World;
using Raylib_cs;

namespace LunarRay.Meshing.Tests;

[TestClass]
public sealed class NativeSurfaceUploadTests
{
    [TestMethod]
    [TestCategory("NativeGpu")]
    public void UploadedIndexedTriangleDrawsAtANonzeroWorldOrigin()
    {
        if (Environment.GetEnvironmentVariable("LUNARRAY_TEST_NATIVE_GPU") != "1")
            Assert.Inconclusive("Set LUNARRAY_TEST_NATIVE_GPU=1 to run with a native graphics context.");

        Raylib.SetConfigFlags(ConfigFlags.HiddenWindow);
        Raylib.InitWindow(96, 96, "LunarRay surface uploader smoke test");
        try
        {
            SurfaceVertex[] vertices =
            [
                new(new Vector3(-1, -1, 0), Vector3.UnitZ, Vector2.Zero),
                new(new Vector3(1, -1, 0), Vector3.UnitZ, Vector2.UnitX),
                new(new Vector3(0, 1, 0), Vector3.UnitZ, Vector2.UnitY),
            ];
            var descriptor = new SurfaceMaterial("smoke", null, null, null, OctreeFace.Front,
                SurfaceOpacity.Opaque, SurfaceFeather.None, false);
            var source = new SurfaceMesh([new SurfaceSection(descriptor, null, vertices, [0, 1, 2])], [], [], [], [], default);
            using var uploaded = SurfaceUpload<RaylibSurfaceBatch>.Create(SurfaceDrawBatches.Convert(source),
                batch => RaylibSurfaceBatch.Upload(batch, Environment.CurrentManagedThreadId));
            var frame = Raylib.LoadRenderTexture(96, 96);
            var material = Raylib.LoadMaterialDefault();
            try
            {
                Raylib.BeginTextureMode(frame);
                Raylib.ClearBackground(Color.Black);
                var origin = new Vector3(27, 9, 16);
                Raylib.BeginMode3D(new Camera3D(origin + new Vector3(0, 0, 4), origin, Vector3.UnitY, 45, CameraProjection.Perspective));
                Raylib.DrawMesh(uploaded.Batches.Single().Mesh, material, RaylibSurfaceBatch.Translate(origin));
                Raylib.EndMode3D();
                Raylib.EndTextureMode();

                var image = Raylib.LoadImageFromTexture(frame.Texture);
                try
                {
                    var pixel = Raylib.GetImageColor(image, 48, 48);
                    Assert.IsGreaterThan(128, (int)pixel.R);
                }
                finally { Raylib.UnloadImage(image); }
            }
            finally
            {
                Raylib.UnloadMaterial(material);
                Raylib.UnloadRenderTexture(frame);
            }
        }
        finally { Raylib.CloseWindow(); }
    }
}
