using LunarRay.Core;
using Raylib_cs;

namespace LunarRay.Editor.Tests;

[TestClass]
public sealed class InputWheelBindingTests
{
    internal sealed class WheelBackend : IInputBackend
    {
        public float Wheel;
        public int WheelCalls;
        public bool Pressed;
        public HashSet<KeyboardKey> Down { get; } = new();
        public bool IsKeyDown(KeyboardKey key) => Down.Contains(key);
        public bool IsKeyPressed(KeyboardKey key) => Pressed && key == KeyboardKey.J;
        public bool IsKeyReleased(KeyboardKey key) => false;
        public bool IsMouseButtonDown(MouseButton button) => false;
        public bool IsMouseButtonPressed(MouseButton button) => Pressed && button == MouseButton.Left;
        public bool IsMouseButtonReleased(MouseButton button) => false;
        public float GetMouseWheelMove() { WheelCalls++; return Wheel; }
    }

    [TestMethod]
    public void NativeWheelSampledOncePerFrame()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.BeginFrame();
        Assert.AreEqual(1, backend.WheelCalls);
        reg.Update();
        Assert.AreEqual(1, backend.WheelCalls);
    }

    [TestMethod]
    public void ExplicitBeginFrameThenUpdateUsesCachedSample()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.BeginFrame();
        backend.Wheel = 9f;
        reg.Update();
        Assert.AreEqual(1f, reg.GetMouseWheelMove());
    }

    [TestMethod]
    public void DirectUpdateCallerSamplesOnce()
    {
        var backend = new WheelBackend { Wheel = 2f };
        var reg = new KeyBindingRegistry(backend);
        reg.Update();
        Assert.AreEqual(1, backend.WheelCalls);
        Assert.AreEqual(2f, reg.GetMouseWheelMove());
    }

    [TestMethod]
    public void RepeatedCachedReadsAreStable()
    {
        var backend = new WheelBackend { Wheel = 1.5f };
        var reg = new KeyBindingRegistry(backend);
        reg.BeginFrame();
        Assert.AreEqual(1.5f, reg.GetMouseWheelMove());
        Assert.AreEqual(1.5f, reg.GetMouseWheelMove());
    }

    [TestMethod]
    public void PreDispatchQueryUsesCurrentSampleEvenWhenUpdateIsSkipped()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.BeginFrame();
        Assert.AreEqual(1f, reg.GetMouseWheelMove());
        reg.RegisterBinding("ui_dismiss", "MouseWheelUp");
        Assert.IsTrue(reg.WasPressed("ui_dismiss"));
        backend.Wheel = 0;
        reg.BeginFrame();
        Assert.IsFalse(reg.WasPressed("ui_dismiss"));
        reg.Update();
        Assert.IsFalse(reg.WasPressed("ui_dismiss"));
        Assert.AreEqual(2, backend.WheelCalls);
    }

    [TestMethod]
    public void WheelChordParsingAndFormatting()
    {
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("MouseWheelUp", out var up));
        Assert.AreEqual("MouseWheelUp", up.ToString());
        Assert.IsTrue(KeyBindingRegistry.TryParseChord("Ctrl+MouseWheelDown", out var down));
        Assert.AreEqual("Ctrl+MouseWheelDown", down.ToString());
    }

    [TestMethod]
    public void WheelPressOnlyStateQueries()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        reg.BeginFrame();
        reg.Update();
        Assert.IsTrue(reg.WasPressed("MouseWheelUp"));
        Assert.IsFalse(reg.IsDown("MouseWheelUp"));
        Assert.IsFalse(reg.WasReleased("MouseWheelUp"));
    }

    [TestMethod]
    public void WheelModifierSpecificity()
    {
        var backend = new WheelBackend { Wheel = 1f };
        backend.Down.Add(KeyboardKey.LeftControl);
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("plain", "MouseWheelUp");
        reg.RegisterBinding("ctrl", "Ctrl+MouseWheelUp");
        int plain = 0, ctrl = 0;
        reg.RegisterPressAction("plain", () => { plain++; return true; });
        reg.RegisterPressAction("ctrl", () => { ctrl++; return true; });
        reg.BeginFrame();
        reg.Update();
        Assert.AreEqual(0, plain);
        Assert.AreEqual(1, ctrl);
    }

    [TestMethod]
    public void MultipleCompletedStepsDispatchMultipleTimes()
    {
        var backend = new WheelBackend { Wheel = 2.3f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        reg.RegisterPressAction("up", () => { calls++; return true; });
        reg.BeginFrame();
        reg.Update();
        Assert.AreEqual(2, calls);
    }

    [TestMethod]
    public void IndependentClaimingPerStep()
    {
        var backend = new WheelBackend { Wheel = 2f };
        var reg = new KeyBindingRegistry(backend);
        backend.Down.Add(KeyboardKey.LeftShift);
        reg.RegisterBinding("a", "Shift+MouseWheelUp");
        reg.RegisterBinding("b", "MouseWheelUp");
        int a = 0, b = 0;
        reg.RegisterPressAction("a", () => { a++; return a == 1; });
        reg.RegisterPressAction("b", () => { b++; return false; });
        reg.BeginFrame();
        reg.Update();
        Assert.AreEqual(2, a);
        Assert.AreEqual(1, b);
    }

    [TestMethod]
    public void FractionalAccumulationAndReversal()
    {
        var backend = new WheelBackend();
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        reg.RegisterBinding("down", "MouseWheelDown");
        var calls = new List<string>();
        reg.RegisterPressAction("up", () => { calls.Add("up"); return true; });
        reg.RegisterPressAction("down", () => { calls.Add("down"); return true; });
        foreach (float delta in new[] { .75f, -.5f, -.75f, -.5f, 2.25f, -2.25f })
        {
            backend.Wheel = delta;
            reg.Update();
        }
        CollectionAssert.AreEqual(new[] { "down", "up", "up", "down", "down" }, calls);
    }

    [TestMethod]
    public void ModifierTransitionResetsIncomplete()
    {
        var backend = new WheelBackend { Wheel = 0.6f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        reg.BeginFrame(); reg.Update();

        backend.Down.Add(KeyboardKey.LeftControl);
        backend.Wheel = 0.6f;
        reg.BeginFrame(); reg.Update();
        // incomplete 0.6 from previous frame discarded, so no step
        Assert.IsFalse(reg.WasPressed("MouseWheelUp"));
    }

    [TestMethod]
    public void SuppressionTransitionDiscardsFractional()
    {
        var backend = new WheelBackend { Wheel = 0.6f };
        var reg = new KeyBindingRegistry(backend);
        var token = Tokens.Create("t", "test");
        reg.SuppressGate.BindToken(token);
        reg.RegisterBinding("up", "MouseWheelUp");
        var calls = new List<int>();
        reg.RegisterPressAction("up", () => { calls.Add(3); return true; }, 30);
        reg.RegisterPressAction("up", () => { calls.Add(1); return true; }, 10, suppressible: false);
        reg.RegisterPressAction("up", () => { calls.Add(2); return false; }, 20, suppressible: false);
        reg.Update();
        reg.BeginFrame();
        Assert.IsTrue(reg.WasPressed("up"));
        using (token.Acquire("test", "claim"))
        {
            reg.Update(); // UI acquired suppression after BeginFrame.
            Assert.IsFalse(reg.WasPressed("up"));
            backend.Wheel = 1.75f;
            reg.Update();
            CollectionAssert.AreEqual(new[] { 2, 1, 2, 1 }, calls);
        }
        backend.Wheel = .75f;
        reg.Update();
        Assert.IsFalse(reg.WasPressed("up"));
        backend.Wheel = .25f;
        reg.Update();
        CollectionAssert.AreEqual(new[] { 2, 1, 2, 1, 3 }, calls);
    }

    [TestMethod]
    public void UnsuppressibleWheelHandlerRunsUnderSuppression()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        var token = Tokens.Create("t2", "test");
        reg.SuppressGate.BindToken(token);
        reg.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        reg.RegisterPressAction("up", () => { calls++; return true; }, suppressible: false);
        using (token.Acquire("test", "claim"))
        {
            reg.BeginFrame(); reg.Update();
        }
        Assert.AreEqual(1, calls);
    }

    [TestMethod]
    public void NoStaleFractionalAfterSkippedDispatch()
    {
        var backend = new WheelBackend { Wheel = 0.6f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        reg.BeginFrame(); reg.Update(); // establish remainder
        reg.BeginFrame(); // skipped dispatch
        backend.Wheel = 0.5f;
        reg.BeginFrame();
        reg.Update();
        Assert.IsFalse(reg.WasPressed("MouseWheelUp"));
    }

    [TestMethod]
    public void ReservationWithoutExplicitBeginFrameDoesNotDoubleSample()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        reg.RegisterPressAction("up", () => { calls++; return true; });
        reg.ReservePressChord(InputChord.FromWheel(MouseWheelDirection.Up));
        reg.Update();
        Assert.AreEqual(1, backend.WheelCalls);
        Assert.AreEqual(0, calls);
    }

    [TestMethod]
    public void WheelReservationBlocksGameplay()
    {
        var backend = new WheelBackend { Wheel = 1f };
        var reg = new KeyBindingRegistry(backend);
        reg.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        reg.RegisterPressAction("up", () => { calls++; return true; });
        reg.BeginFrame();
        reg.ReservePressChord(InputChord.FromWheel(MouseWheelDirection.Up));
        reg.Update();
        Assert.AreEqual(0, calls);
        Assert.IsFalse(reg.WasPressed("up"));
    }

    [TestMethod]
    public void DirectReservationsCoverAllPrimariesAndExpireIndependently()
    {
        var backend = new WheelBackend { Wheel = -1, Pressed = true };
        backend.Down.Add(KeyboardKey.LeftControl);
        var reg = new KeyBindingRegistry(backend);
        var calls = new List<string>();
        foreach (string action in new[] { "J", "MouseLeft", "MouseWheelDown" })
        {
            reg.RegisterBinding(action, "Ctrl+" + action);
            reg.RegisterPressAction(action, () => { calls.Add(action); return true; });
        }
        reg.ReservePressChord(InputChord.FromKey(KeyboardKey.J));
        reg.ReservePressChord(InputChord.FromMouse(MouseButton.Left));
        reg.ReservePressChord(InputChord.FromWheel(MouseWheelDirection.Up));
        reg.Update();
        Assert.AreEqual(0, calls.Count);
        Assert.IsFalse(reg.WasPressed("J"));
        Assert.IsFalse(reg.WasPressed("MouseLeft"));
        Assert.IsFalse(reg.WasPressed("MouseWheelDown"));
        reg.ReservePressChord(InputChord.FromKey(KeyboardKey.J));
        reg.Update();
        CollectionAssert.AreEquivalent(new[] { "MouseLeft", "MouseWheelDown" }, calls);
        calls.Clear();
        reg.Update();
        Assert.AreEqual(3, calls.Count);
        Assert.AreEqual(3, backend.WheelCalls);
    }

    [TestMethod]
    public void AbandonedReservationsExpireAtExplicitBeginAndDiscardPartialSteps()
    {
        var backend = new WheelBackend { Wheel = .75f, Pressed = true };
        var reg = new KeyBindingRegistry(backend);
        reg.Update();
        backend.Wheel = 2.5f;
        reg.BeginFrame();
        reg.ReservePressChord(InputChord.FromKey(KeyboardKey.J));
        reg.ReservePressChord(InputChord.FromMouse(MouseButton.Left));
        reg.ReserveWheel();
        Assert.IsFalse(reg.WasPressed("MouseWheelUp"));
        backend.Wheel = 1.25f;
        reg.BeginFrame();
        Assert.IsTrue(reg.WasPressed("J"));
        Assert.IsTrue(reg.WasPressed("MouseLeft"));
        Assert.IsTrue(reg.WasPressed("MouseWheelUp"));
        reg.RegisterBinding("up", "MouseWheelUp");
        int calls = 0;
        reg.RegisterPressAction("up", () => { calls++; return true; });
        reg.Update();
        Assert.AreEqual(1, calls);
        Assert.AreEqual(3, backend.WheelCalls);
    }
}
