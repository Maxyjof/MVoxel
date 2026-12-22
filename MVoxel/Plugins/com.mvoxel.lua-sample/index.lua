function activate(host)
  host.registerAutomation("mvoxel.lua.sample", "Lua 示例自动化")
  host.registerCommand("mvoxel.lua.sample.status", "读取 Lua 示例状态")
  host.registerCommand("mvoxel.lua.sample.timeout", "Lua 超时测试")
  if host.canRegister("editor.panel") then
    host.registerPanel("mvoxel.lua.sample", "Lua 示例面板", "MVoxel " .. host.capabilities.hostVersion ..
      "\n此示例展示 Lua 插件的命令、自动化入口和组件注册。")
  end
  host.registerComponent("mvoxel.lua.sample.marker", "Lua 示例组件", "示例", '{"标签":"Lua","启用":true}')
end

function runAutomation(id, payload)
  return { accepted = id == "mvoxel.lua.sample", payload = payload }
end

function runCommand(id, payload)
  if id == "mvoxel.lua.sample.timeout" then while true do end end
  return { accepted = id == "mvoxel.lua.sample.status", payload = payload }
end
