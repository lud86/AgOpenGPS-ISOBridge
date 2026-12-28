namespace AgLibrary.VirtualTerminal
{
    /// <summary>What the operator reads when an implement's screens are refused, stop loading, or go away.</summary>
    public static class TerminalNotice
    {
        private const int NoObject = 0xFFFF;

        /// <param name="what">Of the engine's "notice" message: rejected, stopped or lost.</param>
        /// <param name="who">The implement, as the start of a sentence.</param>
        /// <param name="errors">Rejected: byte 2 of the End of Object Pool response (ISO 11783-6 C.2.5).</param>
        /// <param name="pool">Rejected: its byte 7.</param>
        /// <param name="item">Rejected: the faulty object, 65535 for none.</param>
        public static string Text(string what, string who, int errors, int pool, int item)
        {
            switch (what)
            {
                case "rejected":
                    string why = (errors & 2) != 0 ? "pas assez de mémoire" :
                        (pool & 2) != 0 ? "il lui manque un élément" :
                        (pool & 1) != 0 ? "il contient un élément que ce terminal ne connaît pas" : "il contient une erreur";
                    return who + " : écran refusé, " + why + (item == NoObject ? "" : " (objet " + item + ")") + ". Coupe et rallume l'outil ; si cela recommence, envoie le journal.";
                case "stopped":
                    return who + " : le chargement de l'écran s'est arrêté. S'il ne reprend pas, coupe et rallume l'outil.";
                case "lost":
                    return who + " ne répond plus : éteint, débranché, ou passé sur un autre terminal.";
                default:
                    return "";
            }
        }
    }
}
