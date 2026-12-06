{
  lib,
  stdenv,
  buildDotnetModule,
  dotnetCorePackages,
  rustPlatform,
  cmake,
  git,
  perl,
  pkg-config,
  makeWrapper,
  icu,
  openssl,
  zlib,
  zstd,
  mpv,
  yt-dlp,
  ffmpeg,
  version ? "0.0.0-nix",
}:

let
  dotnetRid = dotnetCorePackages.systemToDotnetRid stdenv.hostPlatform.system;

  cleanSrc = lib.cleanSourceWith {
    src = ./..;
    filter =
      path: type:
      let
        base = baseNameOf path;
        excluded = [
          ".git"
          ".cache"
          ".idea"
          "bin"
          "obj"
          "dist"
          "target"
          "TestResults"
        ];
      in
      !(builtins.elem base excluded) && lib.cleanSourceFilter path type;
  };

  pluginDirs = lib.filterAttrs (
    name: type: type == "directory" && lib.hasPrefix "Migurdex.Plugins." name
  ) (builtins.readDir ../Plugins);

  pluginNames = lib.sort (a: b: a < b) (builtins.attrNames pluginDirs);
  pluginProjects = map (name: "Plugins/${name}/${name}.csproj") pluginNames;

  migurdex-native = rustPlatform.buildRustPackage {
    pname = "migurdex-native";
    inherit version;

    src = lib.cleanSourceWith {
      src = ../Migurdex.Native;
      filter =
        path: type:
        baseNameOf path != "target" && lib.cleanSourceFilter path type;
    };

    cargoLock.lockFile = ../Migurdex.Native/Cargo.lock;

    nativeBuildInputs = [
      cmake
      git
      perl
      pkg-config
      rustPlatform.bindgenHook
    ];

    buildInputs = [
      zstd
    ];

    dontUseCmakeConfigure = true;
    doCheck = false;

    installPhase = ''
      runHook preInstall
      so_path="$(find target -path '*/release/libmigurdex_native.so' -print -quit)"
      if [ -z "$so_path" ]; then
        echo "error: libmigurdex_native.so not found in target/" >&2
        exit 1
      fi
      install -Dm755 "$so_path" "$out/lib/libmigurdex_native.so"
      runHook postInstall
    '';
  };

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
buildDotnetModule {
  pname = "migurdex";
  inherit version;

  src = cleanSrc;

  projectFile = [
    "Migurdex.Cli/Migurdex.Cli.csproj"
    "Migurdex.Api/Migurdex.Api.csproj"
  ]
  ++ pluginProjects;

  nugetDeps = ./nuget-deps.json;

  dotnet-sdk = dotnetCorePackages.sdk_10_0;
  dotnet-runtime = dotnetCorePackages.aspnetcore_10_0;

  selfContainedBuild = false;
  executables = [ ];

  nativeBuildInputs = [ makeWrapper ];

  dotnetBuildFlags = [
    "-p:Version=${version}"
  ];

  installPhase = ''
    runHook preInstall

    mkdir -p "$out/lib/migurdex/api/Plugins" "$out/lib/migurdex/cli" "$out/bin"

    dotnet publish Migurdex.Api/Migurdex.Api.csproj \
      -c Release \
      -r "${dotnetRid}" \
      --no-restore \
      --no-self-contained \
      -p:Version="${version}" \
      -o "$out/lib/migurdex/api"

    install -Dm755 "${migurdex-native}/lib/libmigurdex_native.so" \
      "$out/lib/migurdex/api/libmigurdex_native.so"

    for proj in ${lib.escapeShellArgs pluginProjects}; do
      dotnet publish "$proj" \
        -c Release \
        --no-restore \
        --no-self-contained \
        -p:Version="${version}" \
        -o "$out/lib/migurdex/api/Plugins"
    done

    dotnet publish Migurdex.Cli/Migurdex.Cli.csproj \
      -c Release \
      -r "${dotnetRid}" \
      --no-restore \
      --no-self-contained \
      -p:Version="${version}" \
      -o "$out/lib/migurdex/cli"

    makeWrapper "$out/lib/migurdex/cli/migurdex" "$out/bin/migurdex" \
      --set DOTNET_ROOT "${dotnetCorePackages.aspnetcore_10_0}/share/dotnet" \
      --prefix LD_LIBRARY_PATH : "${runtimeLibraryPath}" \
      --prefix PATH : "${runtimeBinPath}"

    install -Dm644 assets/packaging/migurdex.desktop \
      "$out/share/applications/migurdex.desktop"
    install -Dm644 assets/packaging/io.github.roxyrekt.migurdex.metainfo.xml \
      "$out/share/metainfo/io.github.roxyrekt.migurdex.metainfo.xml"
    install -Dm644 assets/packaging/migurdex.png \
      "$out/share/icons/hicolor/256x256/apps/migurdex.png"
    install -Dm644 assets/packaging/migurdex.svg \
      "$out/share/icons/hicolor/scalable/apps/migurdex.svg"
    install -Dm644 LICENSE \
      "$out/share/licenses/migurdex/LICENSE"

    runHook postInstall
  '';

  passthru = {
    native = migurdex-native;
  };

  meta = {
    description = "Terminal-based Turkish anime search, streaming, and download tool";
    homepage = "https://github.com/roxyrekt/Migurdex";
    license = lib.licenses.gpl3Only;
    platforms = [
      "x86_64-linux"
      "aarch64-linux"
    ];
    mainProgram = "migurdex";
  };
}
