-- Only ordinary BEFORE/AFTER markers are clicked here. Recovery input belongs to the host.
local function mark_phase(phase)
  local capture = assert(rug.capture(), 'capture unavailable')
  local hit = assert(rug.find_image(phase .. '.bmp', 0.99), phase .. ' marker missing')
  local source = hit.observation
  assert(source.frameId == capture.observation.frameId, 'capture identity mismatch')
  rug.set_state(phase .. '_source', source.frameId)
  local request = string.format(
    '{"frameReference":"%s","observationId":"%s","frameId":"%s","runGeneration":%d,"x":%d,"y":%d,"coordinateSpace":"capture-image-pixels","button":0,"mode":1,"policyId":"roi-consistency-v1"}',
    source.frameReference, source.observationId, source.frameId, source.run.runGeneration, hit.x + 23, hit.y + 23)
  local result = rug.click_observed(request)
  rug.set_state(phase .. '_input', result.status .. ':' .. result.reason)
  assert(result.status == 'completed', result.reason)
  local confirmed = assert(rug.wait_image(phase .. '_ack.bmp', 1500, 0.99, 25), phase .. ' not confirmed')
  assert(confirmed.observation.frameId ~= source.frameId, 'marker confirmation reused source')
  rug.set_state(phase .. '_confirmation', confirmed.observation.frameId)
  rug.set_state(phase, (rug.get_state(phase) or 0) + 1)
end

function on_init()
  rug.set_state('init_count', (rug.get_state('init_count') or 0) + 1)
  rug.log('[controlled-semantic-recovery] init')
  local retained = { nonce = 'semantic-coroutine', phase = 1 }
  mark_phase('before')
  local recovery = rug.agent.resolve_anomaly('controlled-semantic-ready', 'The BEFORE marker was independently confirmed.')
  assert(type(recovery) == 'table' and recovery.status == 'resolved')
  assert(retained.nonce == 'semantic-coroutine' and retained.phase == 1)
  assert(rug.get_state('before') == 1 and rug.get_state('init_count') == 1)
  retained.phase = 2
  rug.set_state('recovery_id', recovery.recoveryId)
  rug.set_state('coroutine_preserved', true)
  rug.set_state('continued', (rug.get_state('continued') or 0) + 1)
  rug.log('[controlled-semantic-recovery] continued')
  mark_phase('after')
  rug.log('[controlled-semantic-recovery] after')
  rug.set_state('done', true)
end

function on_tick() rug.sleep(60000) end
function on_stop() rug.log('[controlled-semantic-recovery] stopped') end
