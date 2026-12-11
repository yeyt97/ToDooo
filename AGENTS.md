# 发包规则（ToDooo）

每次发版按这个清单走，**不要跳步**。历史上漏过一次 release 正文、一次安装包里缺 `td.exe`，都是因为跳步。

## 1. 版本号
- 有新功能 / 新命令面 → 中版本：`1.11.0` → `1.12.0`
- 只有修复 / 样式调整 → 补丁：`1.11.2` → `1.11.3`

## 2. 先写 CHANGELOG，再跑脚本
`CHANGELOG.md` 里新起一节：

```markdown
## 1.12.0 · 2026-12-11

### 新增
- …

### 修复
- …
```

`scripts/release.ps1` 的 `[2/7]` 步会抽出这一节生成 `RELEASE_NOTES.md`，CI 拿它当 Release 正文。
**这一节没写，脚本会直接报错中断**——这是故意的，别再发出空正文的 release。

## 3. 跑脚本
```powershell
pwsh -NoProfile -File scripts/release.ps1 -Version 1.12.0
```
它会：改 `ToDooo.csproj` + `app.manifest` 版本 → 生成 `RELEASE_NOTES.md` → `dotnet test` → 发布主程序 → 发布 `cli/td.exe`（单文件自包含） → 打 ZIP + SHA256 → 编译安装包。
- 别加 `-SkipTests`。
- 本机没装 Inno Setup 时 `[7/7]` 会跳过，正常，CI 上会出安装包。

## 4. 提交、打标签、推送
```powershell
git add -A          # 只提交本次改动，别把 roster/、work/ 之类无关目录带进来
git commit -m "release: v1.12.0"
git tag v1.12.0
git push github main --tags
```

## 5. 推送后必须盯 CI（最容易漏的一步）
```powershell
gh -R yeyt97/ToDooo run list --limit 1
gh -R yeyt97/ToDooo run view <run-id> --json jobs --jq '.jobs[].steps[] | "\(.name): \(.status)/\(.conclusion)"'
```
等 `Build installer` 和 `Run softprops/action-gh-release` 变绿，然后**核对**：

```powershell
gh -R yeyt97/ToDooo release view v1.12.0 --json assets,body --jq '.assets[].name', '"---"', '.body'
```

四项都要对：
1. Release 存在（只有 tag 不算发布成功）。
2. 资产齐：`*-win-x64.zip`、`*-win-x64.zip.sha256`、`*-setup.exe`、`*-setup.exe.sha256`、`SHA256SUMS.txt`。
3. **正文不为空**，和 `CHANGELOG.md` 那一节一致。
4. ZIP 里含 `ToDooo/cli/td.exe` 和 `ToDooo/skills/todooo/SKILL.md`。

## 6. 收尾
- 告诉用户版本号、资产大小、SHA256、Release 链接。
- 若改动了 `skills/todooo/SKILL.md`，提醒用户 `npx skills update todooo -g` 刷新本地已装的 Skill。

## 已知坑
- CI 只发布主程序时，安装包里不会有 `cli/td.exe`（1.11.0/1.11.1 就是这样漏的）。`release.yml` 里的 `Publish CLI` 步骤不能删。
- `generate_release_notes: true` 对只有 `release: vX` 的提交等于空正文，已改用 `body_path: RELEASE_NOTES.md`。
- 本机 `gh`/`git` 在仓库目录下会报 dubious ownership：用 `git -c safe.directory=D:/projects/todo …`，或 `cd $env:TEMP` 后用 `gh -R <owner>/<repo>`。
