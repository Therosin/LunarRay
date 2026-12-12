using System.Numerics;
using LunarRay.Core;
using LunarRay.Core.Networking;
using LunarRay.Lua;
using MoonSharp.Interpreter;

namespace LunarRay.Editor.Tests;

/// <summary>
/// Focused regression coverage for LocalPlayerPrediction acknowledgement and replay findings.
/// </summary>
[TestClass]
public sealed class LocalPlayerPredictionRegressionTests
{
    private const float StepDt = 1f / 60f;

    private static (LuaState lua, PlayerNode predicted, PlayerNode mirror, LocalPlayerPrediction predictor) CreatePredictor(string controller)
    {
        LuaMainThread.MarkMainThread();
        var lua = new LuaState();
        var predicted = new PlayerNode("Predicted");
        Assert.IsTrue(predicted.BindLuaSource(lua, controller, "test_controller.lua"));
        var mirror = new PlayerNode("Mirror");
        Assert.IsTrue(mirror.BindLuaSource(lua, controller, "test_controller.lua"));
        var predictor = new LocalPlayerPrediction(predicted, StepDt);
        return (lua, predicted, mirror, predictor);
    }

    private const string GroundedController = """
        local bonus = 0

        function on_init(player)
            bonus = 0
        end

        function on_update(player, input, dt)
            if player.is_grounded then
                bonus = bonus + 1
            end
            player.vx = bonus
            player:move_and_slide(dt, player.step_height)
        end

        function on_capture_state(player)
            return { bonus = bonus }
        end

        function on_restore_state(player, snapshot)
            bonus = snapshot.bonus or 0
        end
        """;

    private const string MomentumController = """
        function on_init(player) end
        function on_update(player, input, dt)
            player.vx = player.vx + 1.0
            player:move_and_slide(dt, player.step_height)
        end
        function on_capture_state(player) return { marker = true } end
        function on_restore_state(player, snapshot) end
        """;

    [TestMethod]
    public void CaptureLoss_DropsBufferedMouseAndEdges()
    {
        const string controller = """
            function on_update(player, input, dt)
                if input.captured then player.yaw = player.yaw + input.mouse_dx end
            end
            function on_capture_state(player) return {} end
            function on_restore_state(player, snapshot) end
            """;
        var (lua, player, _, predictor) = CreatePredictor(controller);
        using (lua)
        {
            var sent = new List<PlayerInputCommand>();
            float yaw = player.Yaw;
            predictor.Advance(StepDt / 4, new PlayerInputSnapshot
            {
                captured = true, mouse_dx = 9, jump_pressed = true, fly_toggle_pressed = true
            }, sent.Add);
            predictor.Advance(StepDt / 4, new PlayerInputSnapshot
            {
                mouse_dx = 100, jump_pressed = true, fly_toggle_pressed = true
            }, sent.Add);
            predictor.Advance(StepDt / 2, new PlayerInputSnapshot { captured = true }, sent.Add);
            Assert.HasCount(1, sent);
            Assert.AreEqual(yaw, player.Yaw, 0.0001f);
            Assert.IsFalse(sent[0].JumpPressed);
            Assert.IsFalse(sent[0].FlyTogglePressed);
            Assert.IsEmpty(predictor.PendingJumpEdgeIds);
            Assert.IsEmpty(predictor.PendingFlyEdgeIds);
        }
    }

    [TestMethod]
    public void Reconcile_ReplaysOriginalInputAndPreUpdateAim()
    {
        const string controller = """
            function on_update(player, input, dt)
                player.vx = player.yaw
                if input.captured then player.yaw = player.yaw + input.mouse_dx * input.mouse_sensitivity end
                player:move_and_slide(dt, player.step_height)
            end
            function on_capture_state(player) return {} end
            function on_restore_state(player, snapshot) end
            """;
        var (lua, predicted, mirror, predictor) = CreatePredictor(controller);
        using (lua)
        {
            var input = new PlayerInputSnapshot { captured = true, mouse_dx = 2, mouse_sensitivity = 0.1f };
            predictor.Advance(StepDt, input, null);
            float expectedVelocity = predicted.Velocity.X;
            float expectedYaw = predicted.Yaw;
            Assert.IsTrue(predictor.Reconcile(0, 1, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, 0));
            Assert.AreEqual(expectedVelocity, predicted.Velocity.X, 0.0001f);
            Assert.AreEqual(expectedYaw, predicted.Yaw, 0.0001f);
        }
    }

    [TestMethod]
    public void Reconcile_DoesNotAdvancePresentationSmoothing()
    {
        const string controller = """
            function on_update(player, input, dt) player.eye_height = 0.5 end
            function on_capture_state(player) return {} end
            function on_restore_state(player, snapshot) end
            """;
        var (lua, predicted, mirror, predictor) = CreatePredictor(controller);
        using (lua)
        {
            predictor.Advance(StepDt, new PlayerInputSnapshot(), null);
            float eyeOffset = predicted.GetVisualEyePosition().Y - predicted.Position.Y;
            Assert.IsTrue(predictor.Reconcile(0, 1, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, 0));
            Assert.AreEqual(eyeOffset, predicted.GetVisualEyePosition().Y - predicted.Position.Y, 0.0001f);
        }
    }

    [TestMethod]
    public void Reconcile_RestoresBodyMetricsBeforeReplay()
    {
        const string controller = """
            function on_update(player, input, dt)
                player.vx = player.height + player.eye_height
                player.height = 0.8
                player.eye_height = 0.5
            end
            function on_capture_state(player) return {} end
            function on_restore_state(player, snapshot) end
            """;
        var (lua, predicted, mirror, predictor) = CreatePredictor(controller);
        using (lua)
        {
            predictor.Advance(StepDt, new PlayerInputSnapshot(), null);
            float expected = predicted.Velocity.X;
            Assert.IsTrue(predictor.Reconcile(0, 1, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, 0));
            Assert.AreEqual(expected, predicted.Velocity.X, 0.0001f);
        }
    }

    [TestMethod]
    public void Reconcile_ExhaustedHistoryStillResyncsControllerFlightIntent()
    {
        const string controller = """
            local fly = false
            function on_init(player) end
            function on_update(player, input, dt)
                if input.fly_toggle_pressed then fly = not fly end
                player.vx = fly and 100 or 1
            end
            function on_capture_state(player) return { fly = fly } end
            function on_restore_state(player, snapshot)
                fly = player.is_flying == true
            end
            """;
        var (lua, predicted, _, predictor) = CreatePredictor(controller);
        using (lua)
        {
            // The client toggles flight on, so the controller's intent diverges from authority.
            predictor.Advance(StepDt, new PlayerInputSnapshot { captured = true, fly_toggle_pressed = true }, null);
            Assert.AreEqual(100f, predicted.Velocity.X, 0.001f);

            // The server acknowledges that step but reports grounded, non-flying authority. This
            // empties the replay history, which must still re-run the restore hook so the
            // controller's flight intent follows authoritative IsFlying.
            Assert.IsTrue(predictor.Reconcile(
                1, 1, predicted.Position, predicted.Velocity, predicted.Yaw, predicted.Pitch, movementFlags: 0));
            Assert.AreEqual(0, predictor.PendingStepCount);

            predictor.Advance(StepDt, new PlayerInputSnapshot { captured = true }, null);
            Assert.AreEqual(1f, predicted.Velocity.X, 0.001f,
                "An exhausted replay must still resynchronise controller flight intent to authority.");
        }
    }

    [TestMethod]
    public void Reconcile_AppliesAuthoritativeBodyDimensions()
    {
        var (lua, predicted, _, predictor) = CreatePredictor(MomentumController);
        using (lua)
        {
            predictor.Advance(StepDt, new PlayerInputSnapshot(), null);

            // Stale client prediction sizes that must not survive reconciliation.
            predicted.Height = 3.0f;
            predicted.TargetEyeHeight = 2.5f;

            Assert.IsTrue(predictor.Reconcile(
                1, 1, predicted.Position, predicted.Velocity, predicted.Yaw, predicted.Pitch, movementFlags: 0,
                authoritativeHeight: 1.1f, authoritativeEyeHeight: 0.9f));

            Assert.AreEqual(1.1f, predicted.Height, 0.0001f,
                "The collider height must come from the authoritative snapshot, not client prediction.");
            Assert.AreEqual(0.9f, predicted.TargetEyeHeight, 0.0001f,
                "The eye height must come from the authoritative snapshot, not client prediction.");
        }
    }

    [TestMethod]
    public void Reset_PreservesNetworkSequenceAndRejectsOldServerSteps()
    {
        var (lua, player, _, predictor) = CreatePredictor(MomentumController);
        using (lua)
        {
            predictor.Advance(StepDt, new PlayerInputSnapshot(), null);
            Assert.IsTrue(predictor.Reconcile(1, 10, player.Position, player.Velocity, player.Yaw, player.Pitch, 0));
            predictor.Reset();
            predictor.Advance(StepDt, new PlayerInputSnapshot(), null);
            Assert.AreEqual(2u, predictor.LastSequence);
            Assert.IsFalse(predictor.Reconcile(1, 9, Vector3.Zero, Vector3.Zero, 0, 0, 0));
        }
    }

    [TestMethod]
    public void RepeatedAcknowledgement_NewerServerStep_PreservesPendingHistory()
    {
        var (lua, predicted, mirror, predictor) = CreatePredictor(MomentumController);
        using (lua)
        {
            var input = new PlayerInputSnapshot();

            for (int i = 0; i < 10; i++)
                predictor.Advance(StepDt, input, send: null);

            for (int i = 0; i < 5; i++)
                mirror.Step(input, StepDt);

            Assert.IsTrue(predictor.Reconcile(5, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0));
            Assert.AreEqual(5, predictor.PendingStepCount);

            // Same acknowledgement, but a newer authoritative movement step: must not be ignored
            // and must not rewind or drop the still-pending inputs.
            Assert.IsTrue(predictor.Reconcile(5, 51, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0));
            Assert.AreEqual(10f, predicted.Velocity.X, 0.001f,
                "A repeated acknowledgement with a newer server step must not rewind momentum.");
            Assert.AreEqual(5, predictor.PendingStepCount,
                "Pending history must be preserved when the acknowledgement has not advanced.");
        }
    }

    [TestMethod]
    public void ZeroAcknowledgement_ReconcilesAndReplaysAllPendingInputs()
    {
        var (lua, predicted, mirror, predictor) = CreatePredictor(MomentumController);
        using (lua)
        {
            var input = new PlayerInputSnapshot();

            for (int i = 0; i < 10; i++)
                predictor.Advance(StepDt, input, send: null);

            // No input has been acknowledged yet (ack 0), but authority still advances.
            Assert.IsTrue(predictor.Reconcile(0, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0));
            Assert.AreEqual(10f, predicted.Velocity.X, 0.001f,
                "A zero acknowledgement must still apply authority and replay every pending input.");
            Assert.AreEqual(10, predictor.PendingStepCount,
                "No pending input should be dropped by a zero acknowledgement.");
        }
    }

    [TestMethod]
    public void Reconcile_RefreshesPendingPreStepControllerSnapshots()
    {
        var (lua, predicted, mirror, predictor) = CreatePredictor(GroundedController);
        using (lua)
        {
            var input = new PlayerInputSnapshot();

            // Predicted history is built while not grounded, so its controller bonus stays 0.
            for (int i = 0; i < 10; i++)
                predictor.Advance(StepDt, input, send: null);

            // Authority corrects to a grounded timeline, which alters controller state during replay.
            Assert.IsTrue(predictor.Reconcile(5, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 1));
            Assert.AreEqual(5f, predicted.Velocity.X, 0.001f,
                "Replaying the five unacknowledged steps while grounded should accumulate five bonus steps.");
            Assert.AreEqual(5, predictor.PendingStepCount);

            // Build a server-side state for the later acknowledgement under the same grounded correction.
            var groundedMirror = new PlayerNode("GroundedMirror");
            Assert.IsTrue(groundedMirror.BindLuaSource(lua, GroundedController, "grounded_mirror.lua"));
            for (int i = 0; i < 7; i++)
            {
                groundedMirror.ApplyAuthoritativeMovementState(groundedMirror.Position, groundedMirror.Velocity, groundedMirror.Yaw, groundedMirror.Pitch, 1);
                groundedMirror.Step(input, StepDt);
            }

            // Advancing the acknowledgement to step 7 uses the refreshed step-8 snapshot. Without
            // refresh that snapshot would still carry the stale ungrounded controller state and the
            // replayed bonus would be wrong.
            Assert.IsTrue(predictor.Reconcile(7, 51, groundedMirror.Position, groundedMirror.Velocity, groundedMirror.Yaw, groundedMirror.Pitch, movementFlags: 1));
            Assert.AreEqual(5f, predicted.Velocity.X, 0.001f,
                "The refreshed pre-step snapshot must keep the replayed controller state stable.");
            Assert.AreEqual(3, predictor.PendingStepCount);
        }
    }

    [TestMethod]
    public void StaleAcknowledgement_RejectsWithoutMutation()
    {
        var (lua, predicted, mirror, predictor) = CreatePredictor(MomentumController);
        using (lua)
        {
            var input = new PlayerInputSnapshot();

            for (int i = 0; i < 10; i++)
                predictor.Advance(StepDt, input, send: null);

            for (int i = 0; i < 5; i++)
                mirror.Step(input, StepDt);

            // Acknowledge the first pending step once so history is trimmed and last ack becomes 5.
            Assert.IsTrue(predictor.Reconcile(5, 50, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0));
            Assert.AreEqual(5, predictor.PendingStepCount);

            var pendingBefore = predictor.PendingSequences.ToArray();
            var velocityBefore = predicted.Velocity;

            // A regressing acknowledgement must be rejected outright: no history or player mutation.
            Assert.IsFalse(predictor.Reconcile(1, 51, mirror.Position, mirror.Velocity, mirror.Yaw, mirror.Pitch, movementFlags: 0));
            Assert.AreEqual(5, predictor.PendingStepCount);
            CollectionAssert.AreEqual(pendingBefore, predictor.PendingSequences.ToArray());
            Assert.AreEqual(velocityBefore.X, predicted.Velocity.X, 0.001f);
        }
    }
}
