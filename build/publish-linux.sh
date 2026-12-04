#!/usr/bin/env bash
set -euo pipefail

cd -- "$(dirname -- "$0")/.."
case "$(uname -m)" in
    x86_64) rid=linux-x64 ;;
    aarch64) rid=linux-arm64 ;;
    *) echo "Unsupported CPU architecture" >&2; exit 1 ;;
esac

npm --prefix web ci
npm --prefix web run build
dotnet test tests/ChestCounter.Tests --nologo
dotnet publish src/ChestCounter.Host -c Release -r "$rid" --self-contained true \
    -p:PublishSingleFile=true -p:DebugType=none -o desktop/engine
cargo build --locked --release --features custom-protocol --manifest-path desktop/Cargo.toml

app="ChestCounterSquad-$rid"
install -Dm755 desktop/target/release/ChestCounterSquad "dist/$app/ChestCounterSquad"
install -Dm644 desktop/icons/icon.png "dist/$app/icon.png"
cp -R desktop/engine "dist/$app/"
cp README.md LICENSE NOTICE.md "dist/$app/"
tar -C dist -czf "dist/$app.tar.gz" "$app"
