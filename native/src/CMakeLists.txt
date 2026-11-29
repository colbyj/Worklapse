cmake_minimum_required(VERSION 3.21)
project(worklapse_native C)

find_package(AOM CONFIG REQUIRED)
# CMake's own module: libjpeg-turbo's package config also wants libspng and zlib (for TurboJPEG's image loaders,
# unused here), which can't be found without vcpkg's toolchain file.
find_package(JPEG REQUIRED)
find_package(WebP CONFIG REQUIRED)

add_library(worklapse_native SHARED av1.c color.c image.c)
target_link_libraries(worklapse_native PRIVATE
    AOM::aom
    JPEG::JPEG
    WebP::webp)
set_target_properties(worklapse_native PROPERTIES
    C_STANDARD 11
    C_VISIBILITY_PRESET hidden
    PREFIX "")

if(MSVC)
    target_compile_options(worklapse_native PRIVATE /W4 /O2)
    # The C runtime linked in (/MT), matching vcpkg's x64-windows-static libraries: no VCRUNTIME140.dll needed.
    set_target_properties(worklapse_native PROPERTIES MSVC_RUNTIME_LIBRARY "MultiThreaded")
else()
    target_compile_options(worklapse_native PRIVATE -Wall -Wextra -O2)
endif()

if(CMAKE_SYSTEM_NAME STREQUAL "Linux")
    # Reading text for suggestions: Windows has its own OCR, Linux gets Tesseract (with Leptonica, which it reads
    # pictures through). Tesseract is C++, so the library is linked as C++; Worklapse's own code stays C.
    enable_language(CXX)
    find_package(Tesseract CONFIG REQUIRED)
    target_sources(worklapse_native PRIVATE ocr.c)
    target_link_libraries(worklapse_native PRIVATE Tesseract::libtesseract)
    # The C++ runtime linked in too, so the library still needs only libc and libm: no libstdc++ of a particular
    # version on the machine it runs on.
    set_target_properties(worklapse_native PROPERTIES LINKER_LANGUAGE CXX)
    target_link_options(worklapse_native PRIVATE
        -static-libstdc++
        -static-libgcc
        # Only the wl_* functions are exported, not libaom's, libjpeg's, libwebp's or Tesseract's (nor the C++
        # runtime's): other libraries in the process (Skia has its own libjpeg and libwebp) can't pick up these copies,
        # nor these theirs.
        "LINKER:--exclude-libs,ALL"
        # Code nothing calls (Tesseract's and Leptonica's file reading, renderers) is left out.
        "LINKER:--gc-sections"
        # A missing symbol fails the build here rather than when Worklapse loads the library.
        "LINKER:--no-undefined")
endif()
