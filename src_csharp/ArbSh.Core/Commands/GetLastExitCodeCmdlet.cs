namespace ArbSh.Core.Commands
{
    /// <summary>
    /// يعرض رمز خروج العبارة السابقة في الجلسة.
    /// </summary>
    [ArabicName("رمز-الخروج")]
    [ArabicDescription("يعرض رمز خروج الأمر السابق.")]
    public sealed class GetLastExitCodeCmdlet : CmdletBase
    {
        /// <inheritdoc />
        public override void EndProcessing()
        {
            // The executor records this statement's own code only after it finishes.
            WriteObject(ShellSessionContext.LastExitCode.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }
}
