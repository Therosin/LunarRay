-- Default cellular lava behavior.
-- Uses a slower cadence via lava.yml (simulation.interval = 0.42) and delegates
-- flow, drainage, and opposing-fluid stone/cobble reactions to ctx:StepFluid().

function update(ctx)
    ctx:StepFluid()
end
