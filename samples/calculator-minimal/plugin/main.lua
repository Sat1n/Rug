-- 5D-01: Windows Calculator minimal visual + input + fresh-frame verification loop.
-- Uses official Release x64 host WGC capture, OpenCV template matching (rug.find_image),
-- single Win32SendInput click (coordinates derived strictly from key_7.png match),
-- and fresh-frame visual verification (display_7.png). No hard-coded button position, no retry.

local KEY_7_HALF_W = 16  -- center offset of 32x39 key_7.png template
local KEY_7_HALF_H = 19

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
  local display_roi = {
    x = math.floor(w * 0.45),
    y = math.floor(h * 0.14),
    width = math.max(1, w - math.floor(w * 0.45)),
    height = math.max(1, math.floor(h * 0.24))
  }
  local keypad_roi = {
    x = 0,
    y = math.floor(h * 0.45),
    width = w,
    height = math.max(1, h - math.floor(h * 0.45))
  }

  local initial_zero = rug.find_image('display_0.png', 0.90, display_roi)
  local source_frame_id = capture.observation.frameId
  rug.set_state('source_frame', source_frame_id)
  rug.log(string.format('[calculator-minimal] INITIAL_CHECK frame=%s matchedZero=%s frameSize=%dx%d',
    tostring(source_frame_id), tostring(initial_zero ~= nil), w, h))

  if initial_zero == nil then
    rug.log(string.format('[calculator-minimal] REJECT reason=unexpected_initial_display expected=0 frame=%s input_submitted=false',
      tostring(source_frame_id)))
    rug.set_state('business', 'rejected_unexpected_initial_display')
    rug.set_state('done', true)
    return
  end

  local hit = rug.find_image('key_7.png', 0.90, keypad_roi)
  if hit == nil then
    rug.log(string.format('[calculator-minimal] REJECT reason=key_7_not_located frame=%s input_submitted=false',
      tostring(source_frame_id)))
    rug.set_state('business', 'rejected_key_not_located')
    rug.set_state('done', true)
    return
  end

  local source = hit.observation
  local cx = math.floor(hit.x + KEY_7_HALF_W)
  local cy = math.floor(hit.y + KEY_7_HALF_H)
  rug.set_state('source_observation', source.observationId)
  rug.set_state('click_x', cx)
  rug.set_state('click_y', cy)
  rug.log(string.format('[calculator-minimal] LOCATED key=7 hit=(%d,%d) score=%.4f center=(%d,%d) sourceFrame=%s',
    hit.x, hit.y, hit.similarity, cx, cy, tostring(source.frameId)))

  -- Submit exactly ONE foreground Win32SendInput click. No retry on failure.
  rug.set_state('input_submitted', true)
  local ok, err = pcall(function()
    return rug.click(cx, cy, 'left', 'sendinput')
  end)
  if not ok then
    rug.set_state('input_status', 'failed')
    rug.set_state('input_reason', tostring(err))
    rug.set_state('business', 'stopped_input_error')
    rug.log(string.format('[calculator-minimal] INPUT_ERROR reason=%s x=%d y=%d sourceFrame=%s',
      tostring(err), cx, cy, tostring(source.frameId)))
    rug.set_state('done', true)
    return
  end

  rug.set_state('input_status', 'completed')
  rug.log(string.format('[calculator-minimal] INPUT_COMPLETED mode=Win32SendInput x=%d y=%d sourceFrame=%s',
    cx, cy, tostring(source.frameId)))

  -- Verify display == '7' on a NEW frame captured after the click.
  local saw_new_frame = false
  for attempt = 1, 10 do
    rug.sleep(200)
    local after_cap = rug.capture()
    if after_cap ~= nil and after_cap.observation ~= nil and after_cap.observation.frameId ~= source.frameId then
      saw_new_frame = true
      local after_seven = rug.find_image('display_7.png', 0.78, display_roi)
      local after_zero = rug.find_image('display_0.png', 0.90, display_roi)
      rug.log(string.format('[calculator-minimal] VERIFY_ATTEMPT attempt=%d frame=%s matchedSeven=%s matchedZero=%s',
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
