using System;
using UnityEngine;

/// Car radio stations as data (ticket #41): a name and a playlist of music clips per station. The table lives at
/// Assets/Vice/Art/Audio/Resources/RadioStations.asset; the clips stay outside Resources in Assets/Vice/Art/Audio/Radio and
/// import as Streaming (CarRadioSystem plays them through one AudioSource on the Music mixer group).
[CreateAssetMenu(menuName = "Vice/Radio Stations")]
public class RadioStations : ScriptableObject
{
    [Serializable]
    public struct Station
    {
        public string Name;
        public AudioClip[] Playlist;
        [Tooltip("Seconds added to the shared clock, so stations with the same songs are at different places in them.")]
        public float ClockOffset;
    }

    public Station[] Stations = Array.Empty<Station>();
}
