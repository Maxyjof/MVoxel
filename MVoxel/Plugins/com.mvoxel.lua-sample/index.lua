function activate(host)
  host.registerAutomation("mvoxel.lua.sample", "Lua 示例自动化")
  host.registerCommand("mvoxel.lua.sample.status", "读取 Lua 示例状态")
  host.registerCommand("mvoxel.lua.sample.timeout", "Lua 超时测试")
  if host.canRegister("editor.voxelTool") then
    host.registerVoxelTool("mvoxel.lua.sample.stairs", "生成体素台阶")
  end
  if host.canRegister("editor.panel") then
    host.registerPanel("mvoxel.lua.sample", "Lua 示例面板", "MVoxel " .. host.capabilities.hostVersion ..
      "\n选中一个模型，点击生成体素台阶可预览改动量。输入 {\"steps\":4,\"commit\":true} 再点击可写入。")
  end
  host.registerComponent("mvoxel.lua.sample.marker", "Lua 示例组件", "示例", '{"标签":"Lua","启用":true}')
end

function runAutomation(id, payload)
  return { accepted = id == "mvoxel.lua.sample", payload = payload }
end

function runVoxelTool(id, payload)
  local origin = payload.origin or {0, 0, 0}
  local steps = payload.steps or 4
  assert(type(steps) == "number" and steps % 1 == 0 and steps >= 1 and steps <= 32, "steps: 1..32")
  local cells = {}
  for x = 0, steps - 1 do
    for y = 0, x do
      for z = 0, 2 do
        cells[#cells + 1] = {
          at = {origin[1] + x, origin[2] + y, origin[3] + z},
          rgba = y == x and {244, 198, 136, 255} or {141, 96, 74, 255}
        }
      end
    end
  end
  return cells
end

function runCommand(id, payload)
  if id == "mvoxel.lua.sample.timeout" then while true do end end
  return { accepted = id == "mvoxel.lua.sample.status", payload = payload }
end
