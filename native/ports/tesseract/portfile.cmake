# vcpkg's own tesseract port (the baseline's, 5.5.3), trimmed to what Worklapse uses: the LSTM engine reading a picture
# in memory. Without libcurl (pictures from URLs) and libarchive (packed language data), which the baseline's port always
# builds, the legacy engine (tessdata_fast has no model for it), the ScrollView debugging viewer and the training tools.
# No OpenMP: Worklapse reads one picture per thread.
vcpkg_from_github(
    OUT_SOURCE_PATH SOURCE_PATH
    REPO tesseract-ocr/tesseract
    REF "${VERSION}"
    SHA512 c55ad36af09f4ba48df2f32a3e2413764aeee330f5f5468e92be59572fd90b388f0ea3cb7dc0cc89c21ff68f76cd0baaee1ca0a45e648dc8f4819aefdc2749c2
    PATCHES
        fix_static_link_icu.patch
        fix-link-include-path.patch
        target-curl.diff
)

vcpkg_find_acquire_program(PKGCONFIG)

vcpkg_cmake_configure(
    SOURCE_PATH "${SOURCE_PATH}"
    OPTIONS
        -DBUILD_TRAINING_TOOLS=OFF
        -DDISABLE_CURL=ON
        -DDISABLE_ARCHIVE=ON
        -DDISABLE_TIFF=ON
        -DDISABLED_LEGACY_ENGINE=ON
        -DGRAPHICS_DISABLED=ON
        -DOPENMP_BUILD=OFF
        -DENABLE_NATIVE=OFF
        -DENABLE_CCACHE=OFF
        -DINSTALL_CONFIGS=OFF
        -DCMAKE_REQUIRE_FIND_PACKAGE_Leptonica=ON
        -DCMAKE_DISABLE_FIND_PACKAGE_OpenCL=ON
        -DLeptonica_DIR=YES
        -DLEPT_TIFF_RESULT=ON
        "-DPKG_CONFIG_EXECUTABLE=${PKGCONFIG}"
    MAYBE_UNUSED_VARIABLES
        CMAKE_DISABLE_FIND_PACKAGE_OpenCL
        DISABLE_TIFF
        INSTALL_CONFIGS
)

vcpkg_cmake_install()
vcpkg_copy_pdbs()

vcpkg_cmake_config_fixup(CONFIG_PATH lib/cmake/tesseract)

vcpkg_copy_tools(TOOL_NAMES tesseract AUTO_CLEAN)
vcpkg_fixup_pkgconfig()

file(REMOVE_RECURSE "${CURRENT_PACKAGES_DIR}/debug/include")
file(REMOVE_RECURSE "${CURRENT_PACKAGES_DIR}/debug/share")

vcpkg_install_copyright(FILE_LIST "${SOURCE_PATH}/LICENSE")
