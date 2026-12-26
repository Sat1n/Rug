-- 5D-01: Windows Calculator minimal visual + observed-input + fresh-frame verification loop.
-- Uses official Release x64 host exact-window WGC capture (RUG_EXACT_BOUND_CAPTURE=1),
-- full-width OpenCV display templates (440x66 display_0.png / display_7.png so multi-digit
-- values like 70 or 77 cannot match), single observed Win32SendInput click (rug.click_observed
-- with roi-consistency-v1), and fresh-frame visual confirmation. No hard-coded coordinates, no retry.

local KEY_7_HALF_W = 16  -- center offset of 32x39 key_7.png template
local KEY_7_HALF_H = 19
local DISPLAY_TPL_W = 440 -- full-width display_0.png / display_7.png template width
local DISPLAY_TPL_H = 66  -- full-width display_0.png / display_7.png template height

local function capture_with_warmup(max_attempts, interval_ms)
  for _ = 1, max_attempts do
    local cap = rug.capture()
    if cap ~= nil and cap.observation ~= nil then
      return cap
    end
    rug.sleep(interval_ms)
  end
  return nil
end

function on_init()
  rug.set_state('business', 'not_confirmed')
  rug.set_state('input_submitted', false)
  rug.set_state('done', false)

  local capture = capture_with_warmup(10, 150)
  if capture == nil or capture.observation == nil then
    rug.log('[calculator-minimal] REJECT reason=no_frame')
    rug.set_state('business', 'rejected_no_frame')
    rug.set_state('done', true)
    return
  end

  local w = capture.width
  local h = capture.height
  -- Full-width display ROI paired with 440x66 templates guarantees exact single-digit display match
  -- (multi-digit values such as 70 or 77 fail to match display_0.png / display_7.png).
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

  local initial_zero = rug.find_image('display_0.png', 0.90, display_roi)
  local initial_frame_id = capture.observation.frameId
  rug.set_state('source_frame', initial_frame_id)
  rug.log(string.format('[calculator-minimal] INITIAL_CHECK frame=%s matchedExactZero=%s frameSize=%dx%d',
    tostring(initial_frame_id), tostring(initial_zero ~= nil), w, h))

  if initial_zero == nil then
    rug.log(string.format('[calculator-minimal] REJECT reason=unexpected_initial_display expected=0 frame=%s input_submitted=false',
      tostring(initial_frame_id)))
    rug.set_state('business', 'rejected_unexpected_initial_display')
    rug.set_state('done', true)
    return
  end

  -- Locate key_7.png on the EXACT SAME held frame that confirmed display == 0 so the
  -- display value cannot drift between initial check and key localization.
  local hit = rug.find_image('key_7.png', 0.90, keypad_roi)
  if hit == nil then
    rug.log(string.format('[calculator-minimal] REJECT reason=key_7_not_located frame=%s input_submitted=false',
      tostring(initial_frame_id)))
    rug.set_state('business', 'rejected_key_not_located')
    rug.set_state('done', true)
    return
  end

  local source = hit.observation
  assert(source.frameId == initial_zero.observation.frameId, 'display check and key_7 match must share the same frame')
  local cx = math.floor(hit.x + KEY_7_HALF_W)
  local cy = math.floor(hit.y + KEY_7_HALF_H)
  rug.set_state('source_frame', source.frameId)
  rug.set_state('source_observation', source.observationId)
  rug.set_state('click_x', cx)
  rug.set_state('click_y', cy)
  rug.log(string.format('[calculator-minimal] LOCATED key=7 hit=(%d,%d) score=%.4f center=(%d,%d) sourceFrame=%s',
    hit.x, hit.y, hit.similarity, cx, cy, tostring(source.frameId)))

  -- Submit exactly ONE observation-bound foreground Win32SendInput click (mode=0, roi-consistency-sendinput-v1),
  -- guarding BOTH the key_7 target ROI and the matched full-width display_0.png client region so any
  -- display drift (e.g. 0 -> 70) between initial matching and click submission is rejected with SceneChanged.
  local guard_x = math.max(0, math.floor(initial_zero.x))
  local guard_y = math.max(0, math.floor(initial_zero.y))
  local guard_w = math.max(1, math.min(DISPLAY_TPL_W, w - guard_x))
  local guard_h = math.max(1, math.min(DISPLAY_TPL_H, h - guard_y))
  local request = string.format(
    '{"frameReference":"%s","observationId":"%s","frameId":"%s","runGeneration":%d,"x":%d,"y":%d,"coordinateSpace":"capture-image-pixels","button":0,"mode":0,"policyId":"roi-consistency-sendinput-v1","guardRegion":{"x":%d,"y":%d,"width":%d,"height":%d}}',
    source.frameReference, source.observationId, source.frameId, source.run.runGeneration, cx, cy,
    guard_x, guard_y, guard_w, guard_h)
  rug.set_state('input_submitted', true)
  local result = rug.click_observed(request)
  rug.set_state('input_status', result.status)
  rug.set_state('input_reason', result.reason)
  rug.log(string.format('[calculator-minimal] INPUT_RESULT status=%s reason=%s mode=Win32SendInput x=%d y=%d sourceFrame=%s',
    tostring(result.status), tostring(result.reason), cx, cy, tostring(source.frameId)))

  if result.status ~= 'completed' then
    rug.set_state('business', 'stopped_input_' .. tostring(result.reason))
    rug.set_state('done', true)
    return
  end

  -- Verify exact display == '7' on a NEW frame captured after the click.
  local saw_new_frame = false
  for attempt = 1, 10 do
    rug.sleep(200)
    local after_cap = rug.capture()
    if after_cap ~= nil and after_cap.observation ~= nil and after_cap.observation.frameId ~= source.frameId then
      saw_new_frame = true
      local after_seven = rug.find_image('display_7.png', 0.90, display_roi)
      local after_zero = rug.find_image('display_0.png', 0.90, display_roi)
      rug.log(string.format('[calculator-minimal] VERIFY_ATTEMPT attempt=%d frame=%s matchedExactSeven=%s matchedExactZero=%s',
        attempt, tostring(after_cap.observation.frameId), tostring(after_seven ~= nil), tostring(after_zero ~= nil)))
      if after_seven ~= nil and after_zero == nil then
        rug.set_state('confirmation_frame', after_cap.observation.frameId)
        rug.set_state('confirmation_observation', after_seven.observation.observationId)
        rug.set_state('confirmed_display', '7')
        rug.set_state('business', 'confirmed')
        rug.log(string.format('[calculator-minimal] CONFIRMED display=7 score=%.4f confirmFrame=%s sourceFrame=%s',
          after_seven.similarity, tostring(after_cap.observation.frameId), tostring(source.frameId)))
        rug.set_state('done', true)
        return
      end
    end
  end

  local fail_reason = saw_new_frame and 'unconfirmed_timeout' or 'unconfirmed_stale_frame'
  rug.set_state('business', fail_reason)
  rug.log(string.format('[calculator-minimal] UNCONFIRMED reason=%s', fail_reason))
  rug.set_state('done', true)
end

function on_tick()
  rug.sleep(60000)
end

function on_stop()
  rug.log('[calculator-minimal] stopped')
end
