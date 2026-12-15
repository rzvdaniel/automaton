using Automaton.Api.Services;

namespace Automaton.Api.Tests;

[TestFixture]
public class WebAppRuntimeFilePolicyTests
{
    [TestCase("models/ship.glb", "model/gltf-binary")]
    [TestCase("models/ship.gltf", "model/gltf+json")]
    [TestCase("models/ship.bin", "application/octet-stream")]
    [TestCase("audio/theme.ogg", "audio/ogg")]
    [TestCase("audio/click.wav", "audio/wav")]
    public void ModelAndAudioFiles_AreAllowedAndServedWithTheirContentType(string path, string contentType)
    {
        Assert.Multiple(() =>
        {
            Assert.That(WebAppRuntimeFilePolicy.IsAllowedPublicPath(path), Is.True);
            Assert.That(WebAppRuntimeFilePolicy.GetContentType(path), Is.EqualTo(contentType));
        });
    }

    [TestCase("private/ship.glb")]
    [TestCase("secrets/theme.ogg")]
    [TestCase("models/ship.fbx")]
    [TestCase("models/.hidden.glb")]
    public void PrivateFilesAndUnlistedTypes_StayRefused(string path)
        => Assert.That(WebAppRuntimeFilePolicy.IsAllowedPublicPath(path), Is.False);
}
