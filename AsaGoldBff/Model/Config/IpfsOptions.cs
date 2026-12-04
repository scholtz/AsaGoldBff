namespace AsaGoldBff.Model.Config
{
    public class IpfsOptions
    {
        public string IpfsUrl { get; set; }
        public string ApiUrl { get; set; }
        public string User { get; set; }
        public string Password { get; set; }
        /// <summary>
        /// Base url of the git mirror of the project IPFS files. The file is expected at {GitHubUrl}/{hash}. Empty disables the mirror.
        /// </summary>
        public string GitHubUrl { get; set; } = "https://raw.githubusercontent.com/scholtz/gold-asa-frontend/ipfs";
        /// <summary>
        /// Public IPFS gateways (host names) which are queried in parallel with the git mirror and the private node.
        /// </summary>
        public string[] Gateways { get; set; }
        /// <summary>
        /// Time after which the file is reported as not found if no source returned it.
        /// </summary>
        public int TimeoutSeconds { get; set; } = 30;
    }
}
