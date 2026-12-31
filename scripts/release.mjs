#!/usr/bin/env node
/**
 * SooBoo Fences 发布脚本
 *
 * 用法：
 *   npm run release -- 1.0.1                 # 完整发布
 *   npm run release -- 1.0.1 --dry-run       # 只走流程不落盘/不上传（验证用）
 *
 * 流程：
 *   1. 更新版本号（Services/AppConfig.cs 的 AppVersion + SoobooFences.csproj 的 <Version>）
 *   2. 执行 installer/build.ps1 构建 Release 安装包（publish + Obfuscar + Inno Setup）
 *   3. 上传安装包到 GitHub Release（默认仓库 LuckLin520/sooboo_fences）
 *
 * 环境变量：
 *   GH_TOKEN / GITHUB_TOKEN   GitHub Personal Access Token（需 repo 权限，上传 Release 必需）
 *   GITHUB_REPO               目标仓库，默认 LuckLin520/sooboo_fences（可用 --repo 覆盖）
 */

import { readFileSync, writeFileSync, existsSync, statSync } from "node:fs";
import { execFileSync } from "node:child_process";
import { fileURLToPath } from "node:url";
import path from "node:path";

const ROOT = path.resolve(path.dirname(fileURLToPath(import.meta.url)), "..");

// ---------- 参数 ----------
const args = process.argv.slice(2);
const dryRun = args.includes("--dry-run");
const repoArgIdx = args.indexOf("--repo");
const repo = repoArgIdx !== -1 ? args[repoArgIdx + 1] : (process.env.GITHUB_REPO || "LuckLin520/sooboo_fences");
const version = args.find((a, i) => /^\d+\.\d+\.\d+$/.test(a));

if (!version) {
  console.error("用法: npm run release -- <版本号 x.y.z> [--repo owner/name] [--dry-run]");
  process.exit(1);
}
const tag = `v${version}`;
const assetName = `SooBooFences-Setup-${version}.exe`;
const assetPath = path.join(ROOT, "installer", "output", assetName);

const log = (s) => console.log(`\x1b[36m[release]\x1b[0m ${s}`);
const die = (s) => { console.error(`\x1b[31m[release] ✗ ${s}\x1b[0m`); process.exit(1); };
const sh = (cmd, cmdArgs, opts = {}) =>
  execFileSync(cmd, cmdArgs, { stdio: "inherit", cwd: ROOT, shell: false, ...opts });

log(`版本 ${version}  仓库 ${repo}${dryRun ? "  (dry-run，不落盘不上传)" : ""}`);

// ---------- 1) 更新版本号 ----------
const appConfigPath = path.join(ROOT, "Services", "AppConfig.cs");
const csprojPath = path.join(ROOT, "SoobooFences.csproj");

function patchVersion(file, pattern, replacement, label) {
  const content = readFileSync(file, "utf8");
  if (!pattern.test(content)) die(`${label} 中未找到版本号定义: ${file}`);
  if (dryRun) { log(`(dry) 将更新 ${label} 版本号 -> ${version}`); return; }
  writeFileSync(file, content.replace(pattern, replacement), "utf8");
  log(`${label} 版本号 -> ${version}`);
}

patchVersion(appConfigPath, /public const string AppVersion = "[^"]+"/,
  `public const string AppVersion = "${version}"`, "AppConfig.cs");
patchVersion(csprojPath, /<Version>[^<]+<\/Version>/,
  `<Version>${version}</Version>`, "SoobooFences.csproj");

// ---------- 2) 构建 Release 安装包 ----------
const powershell = process.env.SystemRoot
  ? path.join(process.env.SystemRoot, "System32", "WindowsPowerShell", "v1.0", "powershell.exe")
  : "powershell.exe";

if (dryRun) {
  log(`(dry) 将执行: ${path.basename(powershell)} installer/build.ps1 -Version ${version}`);
} else {
  log("构建 Release 安装包（publish + Obfuscar + Inno Setup）...");
  try {
    sh(powershell, ["-NoProfile", "-ExecutionPolicy", "Bypass",
      "-File", path.join("installer", "build.ps1"), "-Version", version]);
  } catch {
    die("构建失败（检查 dotnet / Obfuscar / Inno Setup 6 环境与被占用的 exe）");
  }
}

if (dryRun) {
  log(`(dry) 安装包预期产物: ${assetName}`);
  log("(dry) 流程验证完毕，未做任何修改与上传。");
  process.exit(0);
}

if (!existsSync(assetPath)) {
  die(`未找到安装包 ${assetName}——构建是否成功？`);
}
log(`安装包就绪: ${assetPath} (${(statSync(assetPath).size / 1024 / 1024).toFixed(1)} MB)`);

// ---------- 3) 发布 GitHub Release ----------
const token = process.env.GH_TOKEN || process.env.GITHUB_TOKEN;
if (!token) {
  if (dryRun) {
    log("(dry) 未检测到 GH_TOKEN，正式发布前请设置：GitHub -> Settings -> Developer settings -> Personal access tokens（勾选 repo 权限）");
    log("(dry) 流程验证完毕，未做任何修改与上传。");
    process.exit(0);
  }
  die("未检测到 GH_TOKEN / GITHUB_TOKEN 环境变量，无法发布 GitHub Release");
}

const api = (p) => `https://api.github.com/repos/${repo}${p}`;
const ghHeaders = {
  "Authorization": `Bearer ${token}`,
  "Accept": "application/vnd.github+json",
  "X-GitHub-Api-Version": "2022-11-28",
  "User-Agent": "sooboo-fences-release",
};
async function gh(p, init = {}) {
  const resp = await fetch(api(p), { headers: ghHeaders, ...init });
  const body = resp.status === 204 ? {} : await resp.json().catch(() => ({}));
  return { status: resp.status, ok: resp.ok, body };
}

const releaseBody = [
  `SooBoo Fences v${version}`,
  "",
  "### 更新说明",
  "- 详见提交记录",
  "",
  `### 安装`,
  `- 下载下方 \`${assetName}\`，双击安装（按用户安装，无需管理员）`,
].join("\n");

if (dryRun) {
  log(`(dry) 将创建/更新 Release ${tag} 并上传 ${assetName} 到 ${repo}`);
  log("流程验证完毕，未做任何修改与上传。");
  process.exit(0);
}

log(`查询已有 Release ${tag} ...`);
const existing = await gh(`/releases/tags/${tag}`);
let uploadUrl;
if (existing.status === 200) {
  log(`Release ${tag} 已存在，复用并补充资产`);
  uploadUrl = existing.body.upload_url;
} else if (existing.status === 404) {
  log(`创建 Release ${tag} ...`);
  const created = await gh("/releases", {
    method: "POST",
    body: JSON.stringify({ tag_name: tag, name: `SooBoo Fences ${tag}`, body: releaseBody, draft: false, prerelease: false }),
  });
  if (!created.ok) die(`创建 Release 失败: ${created.status} ${JSON.stringify(created.body)}`);
  uploadUrl = created.body.upload_url;
} else {
  die(`查询 Release 失败: ${existing.status} ${JSON.stringify(existing.body)}`);
}

// 同名资产已存在则先删（等价 --clobber）
// upload_url 可能带模板后缀 {?name,label} 或自带 ?name= 查询参数（创建 Release 时的已知行为），
// 统一剥掉后自行拼接，否则出现双 name 参数导致 "Invalid name for request"
uploadUrl = uploadUrl.split("{")[0].split("?")[0];
const relAssets = await gh(`/releases/tags/${tag}`);
if (relAssets.ok) {
  for (const a of relAssets.body.assets || []) {
    if (a.name === assetName) {
      log(`删除同名旧资产 ${a.name} ...`);
      const del = await gh(`/releases/assets/${a.id}`, { method: "DELETE" });
      if (!del.ok && del.status !== 204) die(`删除旧资产失败: ${del.status}`);
    }
  }
}

log(`上传 ${assetName}（约 155MB，耐心等待）...`);
// 用系统 curl 流式上传，避免整文件读入内存
const uploadEndpoint = `${uploadUrl}?name=${encodeURIComponent(assetName)}&label=${encodeURIComponent(`SooBoo Fences ${tag} 安装包`)}`;
const uploadResp = execFileSync("curl.exe", [
  "-sS", "-X", "POST",
  "-H", `Authorization: Bearer ${token}`,
  "-H", "Content-Type: application/octet-stream",
  "--data-binary", `@${assetPath}`,
  uploadEndpoint,
], { encoding: "utf8" });
const uploaded = JSON.parse(uploadResp);
if (!uploaded.browser_download_url) die(`上传失败: ${uploadResp.slice(0, 500)}`);

log(`✓ 发布完成: ${uploaded.browser_download_url}`);
log(`  Release 页: https://github.com/${repo}/releases/tag/${tag}`);
