using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;
using Xunit;

namespace AlcoBarrier.Tests
{
    public sealed class DataDirectorySecurityTests
    {
        [Fact]
        public void DataDirectorySecurity_GrantsFullControlOnlyToAdministratorsAndSystem()
        {
            DirectorySecurity security = DataDirectory.CreateDataDirectorySecurity();

            Assert.True(security.AreAccessRulesProtected);

            AuthorizationRuleCollection rules =
                security.GetAccessRules(true, true, typeof(SecurityIdentifier));
            Assert.Equal(2, rules.Count);

            var identities = new List<string>();
            foreach (FileSystemAccessRule rule in rules)
            {
                Assert.Equal(AccessControlType.Allow, rule.AccessControlType);
                Assert.Equal(FileSystemRights.FullControl, rule.FileSystemRights);
                Assert.True(rule.InheritanceFlags.HasFlag(InheritanceFlags.ContainerInherit));
                Assert.True(rule.InheritanceFlags.HasFlag(InheritanceFlags.ObjectInherit));
                identities.Add(rule.IdentityReference.Value);
            }

            Assert.Contains("S-1-5-32-544", identities); // BUILTIN\Administrators
            Assert.Contains("S-1-5-18", identities);     // NT AUTHORITY\SYSTEM
        }
    }
}
