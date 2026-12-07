-- Default cellular water behavior.
-- Delegates to the native fast-path helper ctx:StepFluid(), while allowing
-- modders or content authors to override or augment water behavior in Lua.

function update(ctx)
    ctx:StepFluid()
end
