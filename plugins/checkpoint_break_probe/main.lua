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
  local seq = (rug.get_state('before_count') or 0) + 1
  rug.set_state('before_count', seq)
  rug.log('[checkpoint-break-probe] BEFORE count=' .. seq .. ' after=' .. (rug.get_state('after_count') or 0) .. ' token=' .. local_token)
  local saved = rug.checkpoint.commit('panel-ready', '{"position":"after-panel-ready","ready":true}', '["panel-ready"]')
  assert(saved.status == 'committed', saved.error)
  local after = (rug.get_state('after_count') or 0) + 1
  rug.set_state('after_count', after)
  rug.set_state('done', true)
  rug.log('[checkpoint-break-probe] AFTER count=' .. after .. ' seq=' .. seq .. ' token=' .. local_token .. ' status=' .. saved.status .. ' init=' .. (rug.get_state('init_count') or 0))
end
function on_stop()
  rug.log('[checkpoint-break-probe] STOP before=' .. (rug.get_state('before_count') or 0) .. ' after=' .. (rug.get_state('after_count') or 0) .. ' init=' .. (rug.get_state('init_count') or 0))
end
