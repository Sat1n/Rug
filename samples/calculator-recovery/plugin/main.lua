-- 5D-03: Windows Calculator incident recovery + human intervention + declarative template_match loop.
-- Normal path: initial 0 -> locate key_7 on same frame -> click_observed (with display guardRegion) -> confirm 7.
-- Recovery path: initial non-0 (e.g. 70) -> rug.agent.resolve_anomaly('calculator-display-not-zero', ...) ->
-- host archives incident & enters AwaitingHuman -> human clears Calculator to 0 & clicks Verify recovery ->
-- host independently matches immutable display_0.png snapshot -> SAME Lua coroutine resumes ->
-- fresh capture re-verifies 0 -> locate key_7 -> click_observed (with guardRegion) -> confirm 7.

local KEY_7_HALF_W = 16
local KEY_7_HALF_H = 19
local DISPLAY_TPL_W = 440
local DISPLAY_TPL_H = 66

local function capture_with_warmup(max_attempts, interval_ms, exclude_frame_id)
  for _ = 1, max_attempts do
    local cap = rug.capture()
    if cap ~= nil and cap.observation ~= nil then
      if exclude_frame_id == nil or cap.observation.frameId ~= exclude_frame_id then
        return cap
      end
    end
    rug.sleep(interval_ms)
  end
  return nil
end

function on_init()
  local init_count = (rug.get_state('init_count') or 0) + 1
  local coroutine_token = { tag = 'calc-recovery-coro-v1', seq = 1 }

  rug.set_state('init_count', init_count)
  rug.set_state('before_recovery_count', 0)
  rug.set_state('after_recovery_count', 0)
  rug.set_state('stop_count', 0)
  rug.set_state('locals_preserved', false)
  rug.set_state('recovery_requested', false)
  rug.set_state('recovery_id', '')
  rug.set_state('recovery_status', '')
  rug.set_state('business', 'not_confirmed')
  rug.set_state('input_submitted', false)
  rug.set_state('done', false)

  local initial_cap = capture_with_warmup(10, 150, nil)
  if initial_cap == nil or initial_cap.observation == nil then
    rug.log('[calculator-recovery] REJECT reason=no_frame')
    rug.set_state('business', 'rejected_no_frame')
    rug.set_state('done', true)
    return
  end

  local w = initial_cap.width
  local h = initial_cap.height
  local display_roi = {
    x = 0,
    y = math.floor(h * 0.14),
    width = w,
    height = math.max(1, math.floor(h * 0.24))
  }
  local keypad_roi = {
    x = 0,
    y = math.floor(h * 0.45),
    width = w,
    height = math.max(1, h - math.floor(h * 0.45))
  }

  local before_count = (rug.get_state('before_recovery_count') or 0) + 1
  rug.set_state('before_recovery_count', before_count)

  local initial_zero = rug.find_image('display_0.png', 0.90, display_roi)
  local initial_frame_id = initial_cap.observation.frameId
  rug.set_state('initial_frame', initial_frame_id)
  rug.log(string.format('[calculator-recovery] INITIAL_CHECK frame=%s matchedExactZero=%s init=%d before=%d frameSize=%dx%d',
    tostring(initial_frame_id), tostring(initial_zero ~= nil), init_count, before_count, w, h))

  local active_cap = initial_cap
  local active_zero = initial_zero

  if active_zero == nil then
    rug.set_state('recovery_requested', true)
    rug.log(string.format('[calculator-recovery] REQUEST_RECOVERY scenario=calculator-display-not-zero frame=%s', tostring(initial_frame_id)))
    local recovery = rug.agent.resolve_anomaly(
      'calculator-display-not-zero',
      'Calculator initial display is not 0; clear Calculator to 0 and explicitly verify recovery.'
    )
    local preserved = (coroutine_token.tag == 'calc-recovery-coro-v1' and coroutine_token.seq == 1)
    rug.set_state('locals_preserved', preserved)
    rug.set_state('recovery_status', tostring(recovery and recovery.status or 'nil'))
    rug.set_state('recovery_id', tostring(recovery and recovery.recoveryId or ''))
    rug.log(string.format('[calculator-recovery] RECOVERY_RETURNED status=%s recoveryId=%s localsPreserved=%s',
      tostring(recovery and recovery.status or 'nil'),
      tostring(recovery and recovery.recoveryId or ''),
      tostring(preserved)))

    if recovery == nil or recovery.status ~= 'resolved' then
      rug.set_state('business', 'recovery_not_resolved')
      rug.set_state('done', true)
      return
    end
    assert(preserved, 'Lua coroutine locals were not preserved across recovery')

    -- Re-capture a NEW frame after recovery before locating key_7 and submitting observed input.
    active_cap = capture_with_warmup(10, 150, initial_frame_id)
    if active_cap == nil or active_cap.observation == nil then
      rug.set_state('business', 'post_recovery_no_frame')
      rug.set_state('done', true)
      return
    end
    w = active_cap.width
    h = active_cap.height
    display_roi = {
      x = 0,
      y = math.floor(h * 0.14),
      width = w,
      height = math.max(1, math.floor(h * 0.24))
    }
    keypad_roi = {
      x = 0,
      y = math.floor(h * 0.45),
      width = w,
      height = math.max(1, h - math.floor(h * 0.45))
    }
    active_zero = rug.find_image('display_0.png', 0.90, display_roi)
    rug.log(string.format('[calculator-recovery] POST_RECOVERY_CHECK frame=%s matchedExactZero=%s',
      tostring(active_cap.observation.frameId), tostring(active_zero ~= nil)))
    if active_zero == nil then
      rug.set_state('business', 'post_recovery_display_not_zero')
      rug.set_state('done', true)
      return
    end
  else
    rug.set_state('locals_preserved', true)
  end

  local after_count = (rug.get_state('after_recovery_count') or 0) + 1
  rug.set_state('after_recovery_count', after_count)

  local hit = rug.find_image('key_7.png', 0.90, keypad_roi)
  if hit == nil then
    rug.log(string.format('[calculator-recovery] REJECT reason=key_7_not_located frame=%s input_submitted=false',
      tostring(active_cap.observation.frameId)))
    rug.set_state('business', 'rejected_key_not_located')
    rug.set_state('done', true)
    return
  end

  local source = hit.observation
  assert(source.frameId == active_zero.observation.frameId, 'display check and key_7 match must share the same frame')
  local cx = math.floor(hit.x + KEY_7_HALF_W)
  local cy = math.floor(hit.y + KEY_7_HALF_H)
  local guard_x = math.max(0, math.floor(active_zero.x))
  local guard_y = math.max(0, math.floor(active_zero.y))
  local guard_w = math.max(1, math.min(DISPLAY_TPL_W, w - guard_x))
  local guard_h = math.max(1, math.min(DISPLAY_TPL_H, h - guard_y))

  rug.set_state('source_frame', source.frameId)
  rug.set_state('source_observation', source.observationId)
  rug.log(string.format('[calculator-recovery] LOCATED key=7 hit=(%d,%d) score=%.4f center=(%d,%d) sourceFrame=%s',
    hit.x, hit.y, hit.similarity, cx, cy, tostring(source.frameId)))

  local request = string.format(
    '{"frameReference":"%s","observationId":"%s","frameId":"%s","runGeneration":%d,"x":%d,"y":%d,"coordinateSpace":"capture-image-pixels","button":0,"mode":0,"policyId":"roi-consistency-sendinput-v1","guardRegion":{"x":%d,"y":%d,"width":%d,"height":%d}}',
    source.frameReference, source.observationId, source.frameId, source.run.runGeneration, cx, cy,
    guard_x, guard_y, guard_w, guard_h)
  rug.set_state('input_submitted', true)
  local result = rug.click_observed(request)
  rug.set_state('input_status', result.status)
  rug.set_state('input_reason', result.reason)
  rug.log(string.format('[calculator-recovery] INPUT_RESULT status=%s reason=%s mode=Win32SendInput x=%d y=%d sourceFrame=%s',
    tostring(result.status), tostring(result.reason), cx, cy, tostring(source.frameId)))

  if result.status ~= 'completed' then
    rug.set_state('business', 'stopped_input_' .. tostring(result.reason))
    rug.set_state('done', true)
    return
  end

  local saw_new_frame = false
  for attempt = 1, 10 do
    rug.sleep(200)
    local after_cap = rug.capture()
    if after_cap ~= nil and after_cap.observation ~= nil and after_cap.observation.frameId ~= source.frameId then
      saw_new_frame = true
      local after_seven = rug.find_image('display_7.png', 0.90, display_roi)
      local after_zero = rug.find_image('display_0.png', 0.90, display_roi)
      rug.log(string.format('[calculator-recovery] VERIFY_ATTEMPT attempt=%d frame=%s matchedExactSeven=%s matchedExactZero=%s',
        attempt, tostring(after_cap.observation.frameId), tostring(after_seven ~= nil), tostring(after_zero ~= nil)))
      if after_seven ~= nil and after_zero == nil then
        rug.set_state('confirmation_frame', after_cap.observation.frameId)
        rug.set_state('confirmed_display', '7')
        rug.set_state('business', 'confirmed')
        rug.log(string.format('[calculator-recovery] CONFIRMED display=7 score=%.4f confirmFrame=%s sourceFrame=%s init=%d before=%d after=%d recoveryId=%s',
          after_seven.similarity, tostring(after_cap.observation.frameId), tostring(source.frameId),
          init_count, before_count, after_count, tostring(rug.get_state('recovery_id') or '')))
        rug.set_state('done', true)
        return
      end
    end
  end

  local fail_reason = saw_new_frame and 'unconfirmed_timeout' or 'unconfirmed_stale_frame'
  rug.set_state('business', fail_reason)
  rug.log(string.format('[calculator-recovery] UNCONFIRMED reason=%s', fail_reason))
  rug.set_state('done', true)
end

function on_tick()
  rug.sleep(60000)
end

function on_stop()
  local stop_count = (rug.get_state('stop_count') or 0) + 1
  rug.set_state('stop_count', stop_count)
  rug.log(string.format('[calculator-recovery] stopped stop_count=%d', stop_count))
end
