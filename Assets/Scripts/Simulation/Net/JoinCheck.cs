using System.Security.Cryptography;
using System.Text;

namespace Terraform.Net
{
    /// <summary>
    /// How a player shows they know the password without sending it: the server asks a question nobody has
    /// been asked before, and only the password gives the right answer. Someone listening in learns neither
    /// the password nor an answer that works twice.
    /// </summary>
    public static class JoinCheck
    {
        public const int QuestionBytes = 16, AnswerBytes = 32, LongestName = 16;

        public static byte[] Question()
        {
            var q = new byte[QuestionBytes];
            using (var random = RandomNumberGenerator.Create()) random.GetBytes(q);
            return q;
        }

        public static byte[] Answer(string password, byte[] question)
        {
            using (var h = new HMACSHA256(Encoding.UTF8.GetBytes(password ?? ""))) return h.ComputeHash(question);
        }

        /// <summary>Takes as long for a near miss as for a wild guess.</summary>
        public static bool Right(string password, byte[] question, byte[] answer)
        {
            if (question == null || answer == null || answer.Length != AnswerBytes) return false;
            byte[] want = Answer(password, question);
            int wrong = 0;
            for (int i = 0; i < want.Length; i++) wrong |= want[i] ^ answer[i];
            return wrong == 0;
        }

        /// <summary>Easy to read out: no letters or digits that look or sound alike.</summary>
        public static string NewPassword()
        {
            const string from = "abcdefghjkmnpqrstuvwxyz23456789";
            var text = new StringBuilder();
            var one = new byte[1];
            using (var random = RandomNumberGenerator.Create())
                while (text.Length < 10)
                {
                    random.GetBytes(one);
                    if (one[0] < 256 / from.Length * from.Length) text.Append(from[one[0] % from.Length]);
                }
            return text.ToString();
        }

        /// <summary>What others will see over someone's head: short, and no markup or control characters.</summary>
        public static string CleanName(string name, int id)
        {
            var text = new StringBuilder();
            foreach (char c in name ?? "")
                if (text.Length < LongestName && (char.IsLetterOrDigit(c) || c == ' ' || c == '-' || c == '_' || c == '\'' || c == '.')) text.Append(c);
            string clean = text.ToString().Trim();
            return clean.Length > 0 ? clean : "Player " + id;
        }
    }
}
