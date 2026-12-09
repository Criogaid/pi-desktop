import { spawnSync } from "node:child_process";
import { mkdirSync, writeFileSync } from "node:fs";
import { dirname } from "node:path";

const [updater, statusFile, shell, ...args] = process.argv.slice(2);
const update = spawnSync(process.execPath, [updater], { stdio: "inherit" });
if (update.error) console.error(`无法启动更新：${update.error.message}`);
else if (update.status !== 0) console.error(`更新退出码：${update.status ?? update.signal}`);

try {
  mkdirSync(dirname(statusFile), { recursive: true });
  writeFileSync(statusFile, JSON.stringify({ workingSince: null }));
} catch (error) {
  console.error(`无法报告更新结束：${error.message}`);
}

console.log("\n更新进程已退出。可以继续使用 PowerShell，或从左侧关闭终端。");
const terminal = spawnSync(shell, args, { stdio: "inherit" });
if (terminal.error) console.error(`无法启动 PowerShell：${terminal.error.message}`);
process.exitCode = terminal.status ?? 1;
