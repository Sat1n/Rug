function on_init()
  local init_count = (rug.get_state('init_count') or 0) + 1
  rug.set_state('init_count', init_count)
  rug.set_state('before_count', 0)
  rug.set_state('after_count', 0)
  rug.log('[checkpoint-break-probe] INIT count=' .. init_count)
end
function on_tick()
  if rug.get_state('done') then
    rug.sleep(500)
    return
  end
  rug.sleep(2500)
  local local_token = 'keep-local-5c01'
  local step_demo = rug.get_config('checkpoint_step_demo') == true
  local marker = rug.get_config('probe_marker')
  local seq = (rug.get_state('before_count') or 0) + 1
  rug.set_state('before_count', seq)
  rug.log('[checkpoint-break-probe] BEFORE count=' .. seq .. ' after=' .. (rug.get_state('after_count') or 0) .. ' token=' .. local_token)
  local saved = rug.checkpoint.commit('panel-ready', '{"position":"after-panel-ready","ready":true}', '["panel-ready"]')
  assert(saved.status == 'committed', saved.error)
  local after = (rug.get_state('after_count') or 0) + 1
  rug.set_state('after_count', after)
  rug.log('[checkpoint-break-probe] AFTER count=' .. after .. ' seq=' .. seq .. ' token=' .. local_token .. ' status=' .. saved.status .. ' init=' .. (rug.get_state('init_count') or 0))
  if step_demo then
    for next_seq = 2, 3 do
      rug.sleep(750)
      rug.log('[checkpoint-break-probe] STEP_READY seq=' .. next_seq)
      local next_saved = rug.checkpoint.commit('panel-ready', '{"position":"after-panel-ready","ready":true}', '["panel-ready"]')
      assert(next_saved.status == 'committed', next_saved.error)
      assert(local_token == 'keep-local-5c01' and marker == '5c02' and marker == rug.get_config('probe_marker'))
      after = after + 1
      rug.set_state('after_count', after)
      rug.log('[checkpoint-break-probe] STEP_DELIVERED seq=' .. next_seq .. ' count=' .. after .. ' token=' .. local_token .. ' config=' .. marker)
    end
  end
  rug.set_state('done', true)
end
function on_stop()
  rug.log('[checkpoint-break-probe] STOP before=' .. (rug.get_state('before_count') or 0) .. ' after=' .. (rug.get_state('after_count') or 0) .. ' init=' .. (rug.get_state('init_count') or 0))
end
