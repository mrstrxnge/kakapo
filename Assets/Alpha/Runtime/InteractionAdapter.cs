using System.Collections.Generic;
using Alpha.Contract;
using UnityEngine;

namespace Alpha.Runtime
{
    // World-only extension point. The motor receives only a generic interaction.
    // No target IDs, affordance list or direct model access cross WorldLink.
    public abstract class InteractionAdapter : MonoBehaviour
    {
        public abstract string WorldRevision { get; }
        public abstract bool Interact(out bool contact);
        public abstract bool TrySense(out Sensed sensed, out string error);
        public abstract bool TryRestore(IReadOnlyList<WorldMessage> records, out string error);
    }
}
