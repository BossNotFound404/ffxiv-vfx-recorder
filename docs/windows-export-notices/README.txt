Shared runtime notices for FanExport and TowerExport (Windows x64)

Both exporters include the official CPython 3.11.3 Windows runtime and
PyInstaller 6.16.0 bootloader and hooks. Each exporter's _internal/licenses/
contains the PSF license and third-party notices, and PyInstaller's COPYING
with the bootloader exception. Supplementary notices for Expat, libmpdec,
zlib and XZ's liblzma are supplied in this directory.
https://www.python.org/downloads/release/python-3113/
https://github.com/pyinstaller/pyinstaller/tree/v6.16.0

This product includes software developed by the OpenSSL Project for use in
the OpenSSL Toolkit (http://www.openssl.org/). This product includes
cryptographic software written by Eric Young (eay@cryptsoft.com). This
product includes software written by Tim Hudson (tjh@cryptsoft.com).

Both exporters include these upstream Windows wheels and their own notices:

* NumPy 2.4.6, including OpenBLAS, LAPACK and GCC runtime notices and exception
  in _internal/numpy-2.4.6.dist-info/licenses/.
  https://pypi.org/project/numpy/2.4.6/#files
* Pillow 13.0.0, including image or font codecs and their notices in
  _internal/pillow-13.0.0.dist-info/licenses/ and the inventory in sboms/.
  https://pypi.org/project/Pillow/13.0.0/#files
* OpenEXR 3.5.5, with its license in _internal/openexr-3.5.5.dist-info/licenses/.
  This directory includes supplementary notices for Imath 3.2.3, pybind11
  3.1.0 and the OpenEXR source tree's OpenJPH, libdeflate and Zstandard.
  https://github.com/AcademySoftwareFoundation/openexr/blob/v3.5.5/pyproject.toml
  https://github.com/AcademySoftwareFoundation/openexr/tree/v3.5.5/external
  https://github.com/AcademySoftwareFoundation/Imath/tree/v3.2.3
  https://github.com/pybind/pybind11/tree/v3.1.0
  https://pypi.org/project/OpenEXR/3.5.5/#files

Microsoft Visual C++ runtimes supplied with the upstream Windows CPython
distribution and binary wheels are copyright Microsoft Corporation.
https://learn.microsoft.com/cpp/windows/latest-supported-vc-redist
