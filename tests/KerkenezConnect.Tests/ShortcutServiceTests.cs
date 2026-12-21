using System;
using System.IO;
using KerkenezConnect.Common;
using KerkenezConnect.Services;
using Xunit;

namespace KerkenezConnect.Tests
{
    public sealed class ShortcutServiceTests
    {
        [Fact]
        public void StartMenuPaths_ResolveUnderProgramsKerkenezFolder()
        {
            string programs = Environment.GetFolderPath(Environment.SpecialFolder.Programs);
            string expectedFolder = Path.Combine(programs, "Kerkenez");
            string expectedShortcut = Path.Combine(expectedFolder, "Kerkenez Connect.lnk");
            string expectedLegacy = Path.Combine(programs, "Kerkenez Connect.lnk");

            Assert.Equal(expectedFolder, ShortcutService.StartMenuFolderPath);
            Assert.Equal(expectedShortcut, ShortcutService.StartMenuShortcutPath);
            Assert.Equal(expectedLegacy, ShortcutService.LegacyStartMenuShortcutPath);
        }

        [Fact]
        public void CreateShortcutsAt_CreatesKerkenezFolderAndShortcuts_AndCleansUpLegacyShortcut()
        {
            string tempRoot = CreateTempDirectory();
            try
            {
                string targetExe = Path.Combine(tempRoot, "KerkenezConnect.exe");
                File.WriteAllText(targetExe, string.Empty);

                string programsDir = Path.Combine(tempRoot, "Programs");
                Directory.CreateDirectory(programsDir);
                string kerkenezDir = Path.Combine(programsDir, "Kerkenez");
                string startMenuShortcut = Path.Combine(kerkenezDir, "Kerkenez Connect.lnk");
                string legacyShortcut = Path.Combine(programsDir, "Kerkenez Connect.lnk");
                string desktopDir = Path.Combine(tempRoot, "Desktop");
                string desktopShortcut = Path.Combine(desktopDir, "Kerkenez Connect.lnk");

                Assert.True(NativeMethods.CreateShellShortcut(legacyShortcut, targetExe, tempRoot, "Legacy", targetExe));
                Assert.True(File.Exists(legacyShortcut));

                bool ok = ShortcutService.CreateShortcutsAt(
                    targetExe,
                    targetExe,
                    startMenuShortcut,
                    legacyShortcut,
                    desktopShortcut,
                    createDesktop: true,
                    createStartMenu: true);

                Assert.True(ok);
                Assert.True(File.Exists(startMenuShortcut));
                Assert.True(File.Exists(desktopShortcut));
                Assert.False(File.Exists(legacyShortcut));
                Assert.Equal(targetExe, NativeMethods.GetShellShortcutTarget(startMenuShortcut), ignoreCase: true);
                Assert.Equal(targetExe, NativeMethods.GetShellShortcutTarget(desktopShortcut), ignoreCase: true);
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void HealShortcutsAt_HealsLegacyInPlace_WithoutCreatingNewKerkenezFolderShortcut()
        {
            string tempRoot = CreateTempDirectory();
            try
            {
                string oldExe = Path.Combine(tempRoot, "old", "KerkenezConnect.exe");
                string newExe = Path.Combine(tempRoot, "new", "KerkenezConnect.exe");
                Directory.CreateDirectory(Path.GetDirectoryName(oldExe)!);
                Directory.CreateDirectory(Path.GetDirectoryName(newExe)!);
                File.WriteAllText(oldExe, string.Empty);
                File.WriteAllText(newExe, string.Empty);

                string programsDir = Path.Combine(tempRoot, "Programs");
                Directory.CreateDirectory(programsDir);
                string kerkenezDir = Path.Combine(programsDir, "Kerkenez");
                string startMenuShortcut = Path.Combine(kerkenezDir, "Kerkenez Connect.lnk");
                string legacyShortcut = Path.Combine(programsDir, "Kerkenez Connect.lnk");
                string desktopShortcut = Path.Combine(tempRoot, "Desktop", "Kerkenez Connect.lnk");
                string altDesktopShortcut = Path.Combine(tempRoot, "AltDesktop", "Kerkenez Connect.lnk");

                Assert.True(NativeMethods.CreateShellShortcut(legacyShortcut, oldExe, Path.GetDirectoryName(oldExe)!, "Legacy", oldExe));

                ShortcutService.HealShortcutsAt(
                    newExe,
                    newExe,
                    startMenuShortcut,
                    legacyShortcut,
                    desktopShortcut,
                    altDesktopShortcut);

                Assert.True(File.Exists(legacyShortcut));
                Assert.Equal(newExe, NativeMethods.GetShellShortcutTarget(legacyShortcut), ignoreCase: true);
                Assert.False(File.Exists(startMenuShortcut));
                Assert.False(Directory.Exists(kerkenezDir));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        [Fact]
        public void DeleteShortcutsAt_RemovesEmptyKerkenezFolder_AndPreservesNonEmptyFolder()
        {
            string tempRoot = CreateTempDirectory();
            try
            {
                // Case 1: Empty after deleting shortcut -> folder is removed
                string emptyCaseFolder = Path.Combine(tempRoot, "case1", "Kerkenez");
                Directory.CreateDirectory(emptyCaseFolder);
                string emptyCaseShortcut = Path.Combine(emptyCaseFolder, "Kerkenez Connect.lnk");
                File.WriteAllText(emptyCaseShortcut, string.Empty);

                ShortcutService.DeleteShortcutsAt(emptyCaseFolder, emptyCaseShortcut);

                Assert.False(File.Exists(emptyCaseShortcut));
                Assert.False(Directory.Exists(emptyCaseFolder));

                // Case 2: Sibling file present -> folder and sibling are preserved
                string sharedCaseFolder = Path.Combine(tempRoot, "case2", "Kerkenez");
                Directory.CreateDirectory(sharedCaseFolder);
                string sharedCaseShortcut = Path.Combine(sharedCaseFolder, "Kerkenez Connect.lnk");
                string siblingShortcut = Path.Combine(sharedCaseFolder, "Kerkenez Mail.lnk");
                File.WriteAllText(sharedCaseShortcut, string.Empty);
                File.WriteAllText(siblingShortcut, string.Empty);

                ShortcutService.DeleteShortcutsAt(sharedCaseFolder, sharedCaseShortcut);

                Assert.False(File.Exists(sharedCaseShortcut));
                Assert.True(Directory.Exists(sharedCaseFolder));
                Assert.True(File.Exists(siblingShortcut));
            }
            finally
            {
                TryDeleteDirectory(tempRoot);
            }
        }

        private static string CreateTempDirectory()
        {
            string path = Path.Combine(Path.GetTempPath(), "KerkenezConnect.ShortcutTests." + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(path);
            return path;
        }

        private static void TryDeleteDirectory(string path)
        {
            try
            {
                if (Directory.Exists(path))
                {
                    Directory.Delete(path, recursive: true);
                }
            }
            catch { }
        }
    }
}
