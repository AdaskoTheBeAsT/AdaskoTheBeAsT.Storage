using System;
using Amazon;
using Amazon.Runtime;
using Amazon.S3;

namespace AdaskoTheBeAsT.Storage.AwsS3;

internal static class AwsS3ClientFactory
{
    public static AmazonS3Client Create(AwsS3StorageOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle,
        };

        if (!string.IsNullOrWhiteSpace(options.Region))
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region.Trim());
        }

        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl.Trim();
            if (!string.IsNullOrWhiteSpace(options.Region))
            {
                config.AuthenticationRegion = options.Region.Trim();
            }
        }

        if (!string.IsNullOrWhiteSpace(options.AccessKeyId)
            && !string.IsNullOrWhiteSpace(options.SecretAccessKey))
        {
            AWSCredentials credentials = !string.IsNullOrWhiteSpace(options.SessionToken)
                ? new SessionAWSCredentials(
                    options.AccessKeyId.Trim(),
                    options.SecretAccessKey.Trim(),
                    options.SessionToken.Trim())
                : new BasicAWSCredentials(
                    options.AccessKeyId.Trim(),
                    options.SecretAccessKey.Trim());
            return new AmazonS3Client(credentials, config);
        }

        return new AmazonS3Client(config);
    }
}
