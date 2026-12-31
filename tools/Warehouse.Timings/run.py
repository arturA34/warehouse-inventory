"""Run one native desktop/DB cell from the repository root. Python 3.10+, SDK 10."""
import argparse
import contextlib
import hashlib
import json
import os
from pathlib import Path
import platform
import re
import secrets
import shutil
import socket
import subprocess
import sys
import tempfile


def run(*args, **kw):
    return subprocess.run([str(x) for x in args], check=True, **kw)


def probe(*args):
    try:
        return run(*args, capture_output=True, text=True, timeout=15).stdout.strip()
    except (OSError, subprocess.SubprocessError) as err:
        return "unavailable: " + type(err).__name__


def postgres_bin():
    if os.environ.get("PGBIN") and Path(os.environ["PGBIN"]).is_dir():
        return Path(os.environ["PGBIN"])
    if os.environ.get("WAREHOUSE_PG_BIN"):
        return Path(os.environ["WAREHOUSE_PG_BIN"])
    if shutil.which("initdb"):
        return Path(shutil.which("initdb")).parent
    if os.name == "nt":
        candidates = Path(os.environ["ProgramFiles"], "PostgreSQL").glob("*/bin")
    else:
        candidates = Path("/usr/lib/postgresql").glob("*/bin")
    return max(candidates, key=lambda p: int(p.parent.name.split(".")[0]))


@contextlib.contextmanager
def postgres():
    """Private loopback TLS cluster; never connect to an installed service or modify its data."""
    bins = postgres_bin()
    # The hosted Windows runner is elevated, but initdb/pg_ctl drop the Administrators SID.
    # Give only the current account's own SID explicit *inheritable* rights in this fresh folder.
    parent = os.environ.get("RUNNER_TEMP") if os.name == "nt" else None
    with tempfile.TemporaryDirectory(prefix="warehouse-pg-", dir=parent) as root:
        base = Path(root)
        if os.name == "nt":
            sid = run("powershell", "-NoProfile", "-Command",
                      "([System.Security.Principal.WindowsIdentity]::GetCurrent()).User.Value",
                      capture_output=True, text=True).stdout.strip()
            if not re.fullmatch(r"S-1-(?:[0-9]+-)*[0-9]+", sid):
                raise RuntimeError("Could not resolve current Windows account SID")
            run("icacls", base, "/inheritance:r", "/grant:r", f"*{sid}:(OI)(CI)F",
                "*S-1-5-18:(OI)(CI)F")
        data, pw, ca = base / "data", base / "password", base / "ca.crt"
        password = secrets.token_hex(24)
        pw.write_text(password + "\n")
        if os.name != "nt":
            pw.chmod(0o600)
        share = os.environ.get("WAREHOUSE_PG_SHAREDIR")
        run(bins / "initdb", "-D", data, "-U", "bench", "--encoding=UTF8", "--no-locale",
            "--auth=scram-sha-256", "--pwfile", pw, *(["-L", share] if share else []))
        pw.unlink()
        run("openssl", "req", "-x509", "-newkey", "rsa:2048", "-nodes", "-days", "1",
            "-subj", "/CN=Warehouse-test-CA", "-keyout", base / "ca.key", "-out", ca, stderr=subprocess.DEVNULL)
        run("openssl", "req", "-newkey", "rsa:2048", "-nodes", "-subj", "/CN=localhost",
            "-keyout", data / "server.key", "-out", base / "server.csr", stderr=subprocess.DEVNULL)
        if os.name != "nt":
            (data / "server.key").chmod(0o600)
        (base / "extensions").write_text("subjectAltName=DNS:localhost,IP:127.0.0.1\nextendedKeyUsage=serverAuth\n")
        run("openssl", "x509", "-req", "-in", base / "server.csr", "-CA", ca, "-CAkey", base / "ca.key",
            "-CAcreateserial", "-days", "1", "-extfile", base / "extensions", "-out", data / "server.crt")
        with socket.socket() as sock:
            sock.bind(("127.0.0.1", 0))
            port = sock.getsockname()[1]
        with (data / "postgresql.conf").open("a") as out:
            out.write(f"\nlisten_addresses='127.0.0.1'\nport={port}\nunix_socket_directories=''\nssl=on\n")
        try:
            run(bins / "pg_ctl", "-D", data, "-l", base / "pg.log", "-w", "start")
        except subprocess.CalledProcessError:
            if (base / "pg.log").exists():
                print((base / "pg.log").read_text(errors="replace"), file=sys.stderr)
            raise
        try:
            yield (f"Host=127.0.0.1;Port={port};Database=postgres;Username=bench;Password={password};"
                   f"GSS Encryption Mode=Disable;SSL Mode=VerifyFull;Root Certificate={ca}")
        finally:
            run(bins / "pg_ctl", "-D", data, "-m", "fast", "-w", "stop")


def summarize(raw):
    print("COMPLETE:", raw["complete"], flush=True)
    print("META:", json.dumps(raw["meta"], ensure_ascii=False), flush=True)
    for row in raw["samples"]:
        print("SAMPLE:", json.dumps(row), flush=True)
        if row["TargetMs"] is not None and row["ElapsedMs"] > row["TargetMs"]:
            parts = {"storage+service": row["UnitOfWorkMs"],
                     "UI/model before frame": max(0, row["BeforeFrameMs"] - row["UnitOfWorkMs"]),
                     "frame dispatch": max(0, row["ElapsedMs"] - row["BeforeFrameMs"])}
            print("BREACH:", row["Scenario"], "round", row["Round"], "largest measured segment:",
                  max(parts, key=parts.get), json.dumps(parts), flush=True)
    for row in raw["summary"]:
        print("WARM:", json.dumps(row), flush=True)
    if not raw["complete"] or len(raw["samples"]) != 21:
        raise RuntimeError("Incomplete run; see output above")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("provider", choices=("sqlite", "postgres"))
    parser.add_argument("output", type=Path, help="new directory for JSON and environment")
    args = parser.parse_args()
    args.output.mkdir(parents=True, exist_ok=False)
    env = os.environ.copy()
    sha = probe("git", "rev-parse", "HEAD")
    dirty = probe("git", "status", "--porcelain", "--untracked-files=no")
    env["WAREHOUSE_BENCH_SHA"] = sha + ("+workingtree" if dirty else "")
    # Include added-but-not-yet-committed sources in local reproducibility metadata.
    source = run("git", "diff", "--binary", "HEAD", "--", "src", "tests", "tools", ".github", capture_output=True).stdout
    env["WAREHOUSE_BENCH_DIFF"] = hashlib.sha256(source).hexdigest()
    if os.name == "nt":
        cpu = probe("powershell", "-NoProfile", "-Command", "(Get-CimInstance Win32_Processor).Name")
        disk = probe("powershell", "-NoProfile", "-Command", "Get-PhysicalDisk | Select FriendlyName,MediaType,Size | Out-String")
    else:
        cpu = next((line.partition(":")[2].strip() for line in Path("/proc/cpuinfo").read_text().splitlines() if line.startswith("model name")), platform.processor())
        disk = probe("df", "-T", tempfile.gettempdir()) + "\n" + probe("lsblk", "-do", "NAME,TYPE,MODEL,ROTA,SIZE")
    env["WAREHOUSE_BENCH_CPU"] = cpu
    (args.output / "host.json").write_text(json.dumps({
        "cpu": cpu, "os": platform.platform(), "disk": disk, "temp": tempfile.gettempdir(),
        "sdk": probe("dotnet", "--version"), "commit": env["WAREHOUSE_BENCH_SHA"],
        "network": "none (file)" if args.provider == "sqlite" else "verified TLS, TCP loopback, colocated client/server",
    }, indent=2), encoding="utf-8")
    report = args.output.resolve() / "samples.json"
    app = Path("tools/Warehouse.Timings/bin/Release/net10.0/Warehouse.Timings.dll")
    if not app.exists():
        raise FileNotFoundError("Run dotnet build tools/Warehouse.Timings -c Release first")
    with postgres() if args.provider == "postgres" else contextlib.nullcontext() as cs:
        if cs:
            env["WAREHOUSE_BENCH_PG"] = cs
        cmd = ["dotnet", str(app), "--database", args.provider, str(report)]
        if sys.platform.startswith("linux") and not env.get("DISPLAY"):
            cmd = ["xvfb-run", "-a", "-s", "-screen 0 1600x1000x24"] + cmd
        try:
            run(*cmd, env=env, timeout=40*60)
        finally:
            if report.exists():
                summarize(json.loads(report.read_text(encoding="utf-8")))


if __name__ == "__main__":
    main()
