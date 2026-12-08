{
  lib,
  stdenv,
  fetchurl,
  autoPatchelfHook,
  makeWrapper,
  icu,
  openssl,
  zlib,
  zstd,
  mpv,
  yt-dlp,
  ffmpeg,
}:

let
  sources = lib.importJSON ./bin-sources.json;
  inherit (sources) version;

  systemSource =
    sources.systems.${stdenv.hostPlatform.system}
      or (throw "Unsupported system for migurdex-bin: ${stdenv.hostPlatform.system}");

  runtimeLibraryPath = lib.makeLibraryPath [
    icu
    openssl
    zlib
    zstd
    stdenv.cc.cc.lib
  ];

  runtimeBinPath = lib.makeBinPath [
    mpv
    yt-dlp
    ffmpeg
  ];
in
stdenv.mkDerivation {
  pname = "migurdex";
  inherit version;

  src = fetchurl {
    inherit (systemSource) url sha256;
  };

  dontUnpack = true;
  dontConfigure = true;
  dontBuild = true;
  dontStrip = true;

  nativeBuildInputs = [
    autoPatchelfHook
    makeWrapper
  ];

  buildInputs = [
    stdenv.cc.cc.lib
    zlib
    openssl
    icu
    zstd
  ];

  autoPatchelfIgnoreMissingDeps = [
    "liblttng-ust.so.*"
  ];

  preFixup = ''
    addAutoPatchelfSearchPath "$out/lib/migurdex/api"
    addAutoPatchelfSearchPath "$out/lib/migurdex/cli"
  '';

  installPhase = ''
    runHook preInstall

    mkdir -p "$out/lib/migurdex" "$out/bin"
    tar -xzf "$src" -C "$out/lib/migurdex"

    if [ ! -x "$out/lib/migurdex/cli/migurdex" ] || [ ! -x "$out/lib/migurdex/api/Migurdex.Api" ]; then
      echo "error: expected cli/migurdex and api/Migurdex.Api in release archive" >&2
      exit 1
    fi

    makeWrapper "$out/lib/migurdex/cli/migurdex" "$out/bin/migurdex" \
      --prefix LD_LIBRARY_PATH : "${runtimeLibraryPath}" \
      --prefix PATH : "${runtimeBinPath}"

    install -Dm644 ${../assets/packaging/migurdex.desktop} \
      "$out/share/applications/migurdex.desktop"
    install -Dm644 ${../assets/packaging/io.github.roxyrekt.migurdex.metainfo.xml} \
      "$out/share/metainfo/io.github.roxyrekt.migurdex.metainfo.xml"
    install -Dm644 ${../assets/packaging/migurdex.png} \
      "$out/share/icons/hicolor/256x256/apps/migurdex.png"
    install -Dm644 ${../assets/packaging/migurdex.svg} \
      "$out/share/icons/hicolor/scalable/apps/migurdex.svg"
    install -Dm644 ${../LICENSE} \
      "$out/share/licenses/migurdex/LICENSE"

    runHook postInstall
  '';

  meta = {
    description = "Terminal-based Turkish anime search, streaming, and download tool";
    homepage = "https://github.com/roxyrekt/Migurdex";
    license = lib.licenses.gpl3Only;
    sourceProvenance = [ lib.sourceTypes.binaryNativeCode ];
    platforms = builtins.attrNames sources.systems;
    mainProgram = "migurdex";
  };
}
