# OptiPanel

WPF utility for Windows 10/11 with 74 registry-backed settings, per-setting audit, first-change backup, individual rollback, rollback-all, filtering, and a conservative CS2 profile.

## Build without Visual Studio

Push this folder to GitHub with `.github/workflows/build.yml` preserved. GitHub Actions builds a self-contained Windows x64 publish artifact. Open **Actions → Build Windows EXE → latest run → Artifacts → OptiPanel-win-x64**.

## Safety notes

- A backup is stored at `%ProgramData%\\OptiPanel\\backups.json` before the first change to each setting.
- Rollback restores the exact prior value/type, or deletes the value if it did not exist before.
- The CS2 profile applies only entries marked low risk in selected gaming/system categories. Medium-risk entries remain manual.
- Some Windows registry options are version-dependent or cosmetic. This tool does not promise a fixed FPS gain; compare the same CS2 benchmark before and after.
- MMCSS, Windows policies, and background-behavior settings can affect audio, notifications, or other workloads. Review the audit panel before applying.
- Create a Windows restore point before broad system changes. The tool does not disable Defender, security services, or virtualization-based security.
